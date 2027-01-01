using System.Globalization;

namespace CheatL.Core;

public record ExactSearchState(bool Searching, bool Complete, int Matches, long VisitedBytes, bool Overflow)
{
    public ExactScanProgress? Progress { get; init; }
}

// Each requested range counts once. Retry and adjacent-window reads remain in VisitedBytes.
public sealed record ExactScanProgress(long ScannedBytes, long? TotalBytes, TimeSpan Elapsed)
{
    public double BytesPerSecond => Elapsed > TimeSpan.Zero ? ScannedBytes / Elapsed.TotalSeconds : 0;
    public TimeSpan? EstimatedRemaining
    {
        get
        {
            if (TotalBytes is not long total || BytesPerSecond <= 0) return null;
            if (total <= ScannedBytes) return TimeSpan.Zero;
            double secs = (total - ScannedBytes) / BytesPerSecond;
            if (!double.IsFinite(secs) || secs > TimeSpan.FromDays(365).TotalSeconds) return null;
            return TimeSpan.FromSeconds(secs);
        }
    }
}

public sealed partial class Scanner
{
    const int ExactLimit=262144;
    const int ExactChunkSize = 65536;
    const int DefaultExactAlignment = sizeof(int);
    const int MaxProgressRegions = 262144;
    static readonly TimeSpan ProgressPlanBudget = TimeSpan.FromMilliseconds(250);
    static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);
    readonly record struct ExactHit(ulong Address, ulong Block, int Length, NumberKind Kind, double Time, int PreviousIndex = -1);
    readonly record struct ExactPattern(byte[] Bytes, (double Lower, double Upper)? Interval, bool Nonnegative, bool InclusiveLower = false)
    {
        public int Length => Bytes.Length;

        public bool Matches(ReadOnlySpan<byte> sample, NumberKind kind)
        {
            if (Interval is not { } range) return sample.SequenceEqual(Bytes);
            double raw = Numbers.Decode(sample, kind);
            if (!double.IsFinite(raw)) return false;
            bool lowerOk = InclusiveLower ? raw >= range.Lower : raw > range.Lower;
            return lowerOk && raw <= range.Upper && (!Nonnegative || raw >= 0);
        }
    }
    sealed record ExactQuery(Dictionary<NumberKind, ExactPattern> Patterns, string Raw, string Evidence, bool CaptureBits,
        (NumberKind Kind, ExactPattern Pattern)? Packed16 = null, ExactPattern? Range16 = null);
    sealed record ExactBaseline(List<ExactHit> Hits, List<ulong>? ActualBits, string Raw, long VisitedBytes, long ReadBytes, long Failures,
        HashSet<string> DisplayedIds, Candidate[] UnconfirmedCandidates, ExactScanProgress? Progress);
    const int MaxUndoScanDepth = 8;
    readonly List<ExactBaseline> exactUndoHistory = [];
    List<ExactHit>? exactHits;
    List<ulong>? exactActualBits;
    HashSet<string>? exactDisplayedIds;
    bool exactSearching,exactComplete,exactOverflow;
    long exactVisited;
    ExactScanProgress? exactProgress;
    int exactMatchCount;
    string exactRawValue="";
    NumberKind? exactKind;
    Guid exactRequestOwner;
    public ExactSearchState ExactState
    {
        get { lock (gate) return new(exactSearching, exactComplete, Volatile.Read(ref exactMatchCount), exactVisited, exactOverflow) { Progress = exactProgress }; }
    }
    public bool CanUndoScan { get { lock (gate) return !exactSearching && exactUndoHistory.Count > 0; } }
    public int UndoScanDepth { get { lock (gate) return exactUndoHistory.Count; } }

    public void ValidateExactSearch(string text, bool refine = false, NumberKind? kind = null, bool roundUp = false)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            RequireExactSearchReady(refine);
            ReadExactQuery(text, ResolveExactKind(refine, kind), roundUp);
        }
    }

    static ExactQuery ReadExactQuery(string text, NumberKind? kind, bool roundUp)
    {
        text = text.Trim();
        if (!roundUp && TryParseRangeBounds(text, out double rangeLow, out double rangeHigh))
        {
            var rangeBytes = ReadExactPatterns("0", kind);
            var rangePatterns = new Dictionary<NumberKind, ExactPattern>(rangeBytes.Count);
            foreach (var (type, value) in rangeBytes)
                rangePatterns.Add(type, new(value, (rangeLow, rangeHigh), false, InclusiveLower: true));
            ExactPattern? range16 = kind is null
                ? new ExactPattern(new byte[2], (rangeLow, rangeHigh), false, InclusiveLower: true)
                : null;
            return new(rangePatterns, text, $"区间范围匹配 {rangeLow:G15}..{rangeHigh:G15}", true, Packed16: null, Range16: range16);
        }

        string raw = text;
        string evidence;
        int? displayed = null;
        PercentBounds? percentRange = null;
        if (text.Contains('/'))
        {
            var (percent, capacity) = ParsePercentWithCapacity(text);
            var bounds = PercentBounds.From(percent, capacity);
            raw = bounds.Upper.ToString("G29", CultureInfo.InvariantCulture);
            if (roundUp)
            {
                if (decimal.Truncate(percent) != percent)
                    throw new FormatException("按画面向上取整查找时，请填写画面显示的整数百分比。");
                percentRange = bounds;
            }
            evidence = roundUp ? $"按容量换算和画面取整匹配 {text}" : $"按容量换算匹配 {text}";
        }
        else
        {
            displayed = ReadDisplayedInteger(text, roundUp);
            evidence = roundUp ? $"按画面取整匹配 {text}" : $"全范围数值匹配 {text}";
        }

        // An interval decodes the sample, so zero supplies only the supported storage widths.
        var bytes = ReadExactPatterns(percentRange.HasValue ? "0" : raw, kind);
        var patterns = new Dictionary<NumberKind, ExactPattern>(bytes.Count);
        foreach (var (type, value) in bytes)
        {
            (double Lower, double Upper)? interval = percentRange?.RoundedInterval(type);
            if (displayed is { } upper && type is (NumberKind.Float32 or NumberKind.Float64))
                interval = (upper - 1.0, upper);
            patterns.Add(type, new(value, interval, percentRange.HasValue));
        }
        (NumberKind Kind, ExactPattern Pattern)? packed16 = null;
        if (kind is null && !roundUp && !percentRange.HasValue
            && int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i16Candidate))
        {
            if (i16Candidate is >= short.MinValue and <= short.MaxValue)
                packed16 = (NumberKind.Int16, new(BitConverter.GetBytes((short)i16Candidate), null, false));
            else if (i16Candidate is > short.MaxValue and <= ushort.MaxValue)
                packed16 = (NumberKind.UInt16, new(BitConverter.GetBytes((ushort)i16Candidate), null, false));
        }
        return new(patterns, raw, evidence, displayed.HasValue || percentRange.HasValue, packed16);
    }

    static bool TryResolveRefinePattern(ExactQuery query, NumberKind hitKind, out ExactPattern pattern, out NumberKind effectiveKind)
    {
        if (query.Patterns.TryGetValue(hitKind, out var exactPat))
        {
            pattern = exactPat;
            effectiveKind = hitKind;
            return true;
        }
        if (hitKind is NumberKind.Int16 or NumberKind.UInt16)
        {
            if (query.Packed16 is { } p16)
            {
                if (p16.Kind == hitKind)
                {
                    pattern = p16.Pattern;
                    effectiveKind = hitKind;
                    return true;
                }
                if (hitKind == NumberKind.UInt16 && p16.Kind == NumberKind.Int16
                    && p16.Pattern.Bytes.Length == 2 && BitConverter.ToInt16(p16.Pattern.Bytes) >= 0)
                {
                    pattern = p16.Pattern;
                    effectiveKind = NumberKind.UInt16;
                    return true;
                }
                if (hitKind == NumberKind.Int16 && p16.Kind == NumberKind.UInt16)
                {
                    pattern = p16.Pattern;
                    effectiveKind = NumberKind.UInt16;
                    return true;
                }
            }
            if (query.Range16 is { } range16)
            {
                pattern = range16;
                effectiveKind = hitKind;
                return true;
            }
        }
        pattern = default!;
        effectiveKind = hitKind;
        return false;
    }

    static int? ReadDisplayedInteger(string text, bool roundUp)
    {
        if (!roundUp) return null;
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out int value)
            || !Numbers.Plausible(value))
            throw new FormatException("按画面向上取整查找时，请填写画面显示的整数。");
        return value;
    }

    NumberKind? ResolveExactKind(bool refine, NumberKind? kind)
    {
        if (!refine) return kind;
        if (kind != null && kind != exactKind)
            throw new InvalidOperationException("缩小结果沿用首搜类型。要换类型，请重新全范围查找。");
        return exactKind;
    }

    static Dictionary<NumberKind, byte[]> ReadExactPatterns(string text, NumberKind? kind)
    {
        text = text.Trim();
        var patterns=new Dictionary<NumberKind,byte[]>();
        if (kind is { } selected)
        {
            try { patterns.Add(selected, EncodeExactValue(text, selected)); }
            catch (Exception error) when (error is FormatException or OverflowException)
            {
                string range = selected switch
                {
                    NumberKind.Byte => "（0 到 255）",
                    NumberKind.Int16 => "（−32768 到 32767）",
                    NumberKind.UInt16 => "（0 到 65535）",
                    _ => ""
                };
                string valueType = selected is NumberKind.Float32 or NumberKind.Float64 ? "有限数值" : "整数";
                throw new FormatException($"请输入 {selected} 范围内的{valueType}{range}。", error);
            }
            return patterns;
        }

        foreach(var standard in Numbers.DefaultSearchKinds)
        {
            try { patterns[standard]=EncodeExactValue(text,standard); }
            catch(FormatException){} catch(OverflowException){}
        }
        if(patterns.Count==0)throw new FormatException("请输入有限数值，例如当前血量 6。");
        return patterns;
    }

    // Integral decimal/exponent spellings stay exact at each storage width; never pass through binary64.
    static byte[] EncodeExactValue(string text, NumberKind kind) => kind switch
    {
        NumberKind.Byte => [byte.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)],
        NumberKind.Int16 => BitConverter.GetBytes(short.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
        NumberKind.UInt16 => BitConverter.GetBytes(ushort.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
        NumberKind.Int32 => BitConverter.GetBytes(int.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
        NumberKind.Int64 => BitConverter.GetBytes(long.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture)),
        _ => Numbers.Encode(text, kind)
    };

    void RequireExactSearchReady(bool refine)
    {
        if (!memory.IsAlive)
        {
            RetireExactSearch();
            throw new InvalidOperationException(status);
        }
        if(exactSearching)throw new InvalidOperationException("正在查找；可点暂停中止后重查。");
        if(candidates.Values.Any(candidate => candidate.LockedBytes != null))
            throw new InvalidOperationException("请先解除现有数值锁定，再开始新的查找。");
        if(refine && (!exactComplete || exactHits==null || exactOverflow))throw new InvalidOperationException("请先完成一次全范围查找，再输入变化后的数值缩小结果。");
    }

    void RetireExactSearch()
    {
        ClearUnknownSnapshotLocked();
        exactUndoHistory.Clear();
        exactHits = null;
        exactActualBits = null;
        exactComplete = exactOverflow = false;
        status = "游戏进程已退出 · 请重新连接。";
    }

    // One bounded streaming pass: keep compact addresses, never a process-sized snapshot.
    public async Task StartExactAsync(string text, bool refine = false, IReadOnlyList<MemoryRegion>? scope = null,
        NumberKind? kind = null, bool roundUp = false, Guid requestOwner = default, CancellationToken startCancellation = default)
    {
        await lifecycle.WaitAsync(startCancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            ExactBaseline? baseline;
            NumberKind? selected;
            ExactQuery query;
            lock (gate)
            {
                if (requestOwner != Guid.Empty && !CanSearchFromHud)
                    throw new InvalidOperationException("画面辅助查找只在正在观察且没有待复核、已应用或锁定项时可用。");
                RequireExactSearchReady(refine);
                selected = ResolveExactKind(refine, kind);
                query = ReadExactQuery(text, selected, roundUp);
            }
            await StopWorkerAsync();
            startCancellation.ThrowIfCancellationRequested();
            lock(gate)
            {
                RequireExactSearchReady(refine);
                exactRequestOwner = requestOwner;
                if (!refine)
                {
                    ClearUnknownSnapshotLocked();
                    exactUndoHistory.Clear();
                }
                baseline = refine ? new(exactHits!, exactActualBits, exactRawValue, exactVisited, readBytes, failures, exactDisplayedIds!,
                    candidates.Values.Where(c => !c.Confirmed && exactDisplayedIds!.Contains(c.Id)).ToArray(), exactProgress) : null;
                ClearUnconfirmedCandidates();
                exactHits=null;exactActualBits=null;exactDisplayedIds=[];exactComplete=false;exactOverflow=false;exactVisited=0;exactMatchCount=0;
                exactProgress = new(0, null, TimeSpan.Zero);
                exactKind = selected;
                trackingStarted=nextReadDue=clock.Elapsed.TotalSeconds;readBytes=failures=snapshotBytes=0;running=true;discoveryOpen=false;exactSearching=true;
                status=refine?"正在按新数值缩小全部结果…":"全速多线程查找中 · 可随时点「停止扫描」中止";
            }
            int alignment = selected is { } kindOverride
                ? Math.Min(Numbers.Size(kindOverride), DefaultExactAlignment)
                : DefaultExactAlignment;
            StartWorker(token => RunExact(query, alignment, baseline, scope, requestOwner != Guid.Empty, token));
        }
        finally { lifecycle.Release(); }
    }

    // A late opt-out cancels only the pending pass started by that observation.
    public async Task StopPendingExactAsync(Guid requestOwner)
    {
        if (requestOwner == Guid.Empty) return;
        await lifecycle.WaitAsync();
        try
        {
            lock (gate)
            {
                if (disposed || !exactSearching || exactRequestOwner != requestOwner) return;
                cancellation?.Cancel();
            }
            await StopWorkerAsync();
        }
        finally { lifecycle.Release(); }
    }
    async Task RunExact(ExactQuery query, int alignment,
        ExactBaseline? baseline, IReadOnlyList<MemoryRegion>? scope, bool automatic, CancellationToken token)
    {
        var patterns = query.Patterns;
        var previous = baseline?.Hits;
        var found=new List<ExactHit>();var buffer=new byte[ExactChunkSize];
        List<ulong>? actualBits = [];
        bool incompleteCoverage = false;
        TimeSpan started = clock.Elapsed, lastPublication = started;
        long scannedBytes = 0;
        long? totalBytes = null;
        bool Add(ExactHit hit, ReadOnlySpan<byte> sample)
        {
            if(found.Count>=ExactLimit){lock(gate){exactOverflow=true;status="匹配超过262144项，已停止；请换一个较少见的当前值再全范围查找";}return false;}
            found.Add(hit);
            actualBits?.Add(sample.Length switch
            {
                sizeof(byte) => sample[0],
                sizeof(short) => BitConverter.ToUInt16(sample),
                sizeof(int) => BitConverter.ToUInt32(sample),
                _ => BitConverter.ToUInt64(sample)
            });
            return true;
        }

        static byte[] StoredBytes(ulong bits, NumberKind kind) =>
            BitConverter.GetBytes(bits)[..Numbers.Size(kind)];
        void RecordFailedSearchRead(int length)
        {
            Interlocked.Increment(ref failures);
            if (memory.IsAlive) return;
            Interlocked.Add(ref exactVisited, length);
            Interlocked.Add(ref readBytes, length);
            throw new InvalidOperationException("游戏进程已退出。");
        }

        async Task ReadPace(int length)
        {
            Interlocked.Add(ref exactVisited, length);
            await Pace(length, token);
        }

        void PublishProgress(int bytes = 0, bool force = false)
        {
            scannedBytes += bytes;
            TimeSpan now = clock.Elapsed;
            if (!force && now - lastPublication < ProgressInterval) return;
            lastPublication = now;
            lock (gate)
            {
                exactProgress = new(scannedBytes, totalBytes, now - started);
                if (!exactOverflow)
                    exactMatchCount = found.Count;
                if (!exactOverflow)
                    status = $"{(previous == null ? "全范围查找" : "缩小结果")}中 · 已检查 {scannedBytes / 1048576.0:F1} MiB · 匹配 {found.Count} · 可暂停中止";
            }
        }

        IEnumerable<MemoryRegion> PlanRegions(IEnumerable<MemoryRegion> source)
        {
            // Read only bounded region metadata up front. For very large maps, continue
            // through the same enumerator without guessing a percentage or restarting it.
            using var iterator = source.GetEnumerator();
            var pending = new List<MemoryRegion>();
            long plannedBytes = 0;
            while (pending.Count < MaxProgressRegions && clock.Elapsed - started < ProgressPlanBudget)
            {
                token.ThrowIfCancellationRequested();
                if (!iterator.MoveNext())
                {
                    totalBytes = plannedBytes;
                    PublishProgress(force: true);
                    break;
                }
                var region = iterator.Current;
                pending.Add(region);
                if (region.Length is <= 0 or > ExactChunkSize) break;
                plannedBytes += region.Length;
            }
            foreach (var region in pending) yield return region;
            if (totalBytes != null) yield break;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (!iterator.MoveNext()) yield break;
                yield return iterator.Current;
            }
        }
        try
        {
            if (ShouldUseFastExactScan())
            {
                if (previous == null)
                {
                    RunFastFirstScan(query, alignment, scope, found, actualBits,
                        ref incompleteCoverage, ref scannedBytes, ref totalBytes,
                        started, force => PublishProgress(0, force), token);
                    if (exactOverflow) return;
                }
                else
                {
                    RunFastRefineScan(query, previous, found, actualBits,
                        ref scannedBytes, ref totalBytes,
                        started, force => PublishProgress(0, force), token);
                    if (exactOverflow) return;
                }
            }
            else if(previous==null)
            {
                var regions=(IEnumerable<MemoryRegion>?)scope ?? (memory is NativeMemorySource native?native.Regions(true):memory.Regions());
                int pageSize = Environment.SystemPageSize;
                int maxSeamSide = alignment == DefaultExactAlignment ? sizeof(long) - 1 : sizeof(short) - 1;
                var seam = new byte[2 * maxSeamSide];
                MemoryRegion? previousReadable = null;

                async ValueTask<(bool Readable, bool Continue)> ScanWindow(MemoryRegion region, int firstOffset = 0, bool withinRetry = false)
                {
                    token.ThrowIfCancellationRequested();
                    if(!memory.IsAlive)throw new InvalidOperationException("游戏进程已退出。");
                    bool readable = memory.Read(region.Address, buffer, region.Length);
                    double now = clock.Elapsed.TotalSeconds;
                    if (!readable)
                    {
                        RecordFailedSearchRead(region.Length);
                        await ReadPace(region.Length);
                        return (false, true);
                    }
                    int attemptedBytes = region.Length;
                    bool seamReadable = false;
                    ulong seamAddress = 0;
                    int seamBefore = 0, seamLength = 0;
                    double seamTime = 0;
                    if (previousReadable is { } left && region.Address >= left.Address
                        && region.Address - left.Address == (ulong)left.Length)
                    {
                        if (alignment == DefaultExactAlignment && firstOffset == 0 && left.Length >= alignment
                            && left.Length % alignment == 0 && region.Length >= alignment)
                        {
                            seamBefore = alignment;
                            seamLength = sizeof(long);
                        }
                        else if (withinRetry && firstOffset != 0)
                        {
                            // A custom scope can start off a page boundary. Keep its original alignment.
                            seamBefore = Math.Min(left.Length, maxSeamSide);
                            seamLength = seamBefore + Math.Min(region.Length, maxSeamSide);
                        }
                        if (seamLength != 0)
                        {
                            // Sample with one read after both chunks succeed. Never join separately read halves.
                            token.ThrowIfCancellationRequested();
                            seamAddress = region.Address - (ulong)seamBefore;
                            seamReadable = memory.Read(seamAddress, seam, seamLength);
                            seamTime = clock.Elapsed.TotalSeconds;
                            attemptedBytes += seamLength;
                            if (!seamReadable)
                            {
                                RecordFailedSearchRead(attemptedBytes);
                                incompleteCoverage = true;
                            }
                        }
                    }
                    await ReadPace(attemptedBytes);
                    previousReadable = region;
                    if (seamReadable)
                    {
                        int first = (firstOffset + seamBefore) % alignment;
                        foreach (var (kind, pattern) in patterns)
                            for (int i = first; i < seamBefore && i <= seamLength - pattern.Length; i += alignment)
                                if (i + pattern.Length > seamBefore && pattern.Matches(seam.AsSpan(i, pattern.Length), kind))
                                {
                                    ulong address = seamAddress + (ulong)i;
                                    if (!Add(new(address, address, pattern.Length, kind, seamTime), seam.AsSpan(i, pattern.Length)))
                                        return (true, false);
                                }
                    }
                    foreach(var (kind,pattern) in patterns)
                    {
                        // Default four-byte alignment also covers 64-bit Godot values at four-byte offsets.
                        for(int i=firstOffset;i<=region.Length-pattern.Length;i+=alignment)
                        {
                            if (((i - firstOffset) & 4095) == 0) token.ThrowIfCancellationRequested();
                            if(pattern.Matches(buffer.AsSpan(i,pattern.Length), kind)
                                && !Add(new(region.Address+(ulong)i,region.Address,region.Length,kind,now), buffer.AsSpan(i,pattern.Length)))
                                return (true, false);
                        }
                    }
                    if (query.Packed16 is { } p16)
                    {
                        // Also capture packed 2-byte Int16/UInt16 fields (common in older RPG/SLG structs)
                        // without duplicating addresses already matched by Int32 at 4-byte offsets.
                        bool hasInt32 = patterns.TryGetValue(NumberKind.Int32, out var int32Pat);
                        int start16 = (firstOffset & 1) == 0 ? 0 : 1;
                        for (int i = start16; i <= region.Length - 2; i += 2)
                        {
                            if ((i & 4095) == 0) token.ThrowIfCancellationRequested();
                            if (!p16.Pattern.Matches(buffer.AsSpan(i, 2), p16.Kind)) continue;
                            if (hasInt32 && ((i - firstOffset) & 3) == 0 && i + 4 <= region.Length
                                && int32Pat.Matches(buffer.AsSpan(i, 4), NumberKind.Int32))
                                continue;
                            if (!Add(new(region.Address + (ulong)i, region.Address, region.Length, p16.Kind, now), buffer.AsSpan(i, 2)))
                                return (true, false);
                        }
                    }
                    return (true, true);
                }

                foreach (var region in PlanRegions(regions))
                {
                    if (region.Length is <= 0 or > ExactChunkSize) throw new InvalidOperationException("无效扫描块。");
                    var (readable, canContinue) = await ScanWindow(region);
                    if (!canContinue) { PublishProgress(force: true); return; }
                    if (readable) { PublishProgress(region.Length); continue; }
                    if (region.Length <= pageSize)
                    {
                        incompleteCoverage = true;
                        previousReadable = null;
                        PublishProgress(region.Length);
                        continue;
                    }

                    // Retry once per intersected page, including any short outer fragments.
                    for (int offset = 0; offset < region.Length;)
                    {
                        ulong address = checked(region.Address + (ulong)offset);
                        int length = Math.Min(region.Length - offset, pageSize - (int)(address % (ulong)pageSize));
                        int firstOffset = (alignment - offset % alignment) % alignment;
                        (readable, canContinue) = await ScanWindow(new(address, length), firstOffset, withinRetry: offset != 0);
                        if (!canContinue) { PublishProgress(force: true); return; }
                        if (!readable)
                        {
                            incompleteCoverage = true;
                            previousReadable = null;
                        }
                        PublishProgress(length);
                        offset += length;
                    }
                }
            }
            else
            {
                var groups = Enumerable.Range(0, previous.Count).GroupBy(index =>
                {
                    token.ThrowIfCancellationRequested();
                    return (previous[index].Block, previous[index].Length);
                }).ToArray();
                totalBytes = groups.Sum(group => (long)group.Key.Length);
                PublishProgress(force: true);
                foreach(var group in groups)
                {
                    token.ThrowIfCancellationRequested();
                    if(!memory.IsAlive)throw new InvalidOperationException("游戏进程已退出。");
                    bool blockReadable = memory.Read(group.Key.Block, buffer, group.Key.Length);
                    double blockTime = clock.Elapsed.TotalSeconds;
                    if (!blockReadable) RecordFailedSearchRead(group.Key.Length);
                    await ReadPace(group.Key.Length);
                    foreach (int index in group)
                    {
                        token.ThrowIfCancellationRequested();
                        var hit = previous[index];
                        if (!TryResolveRefinePattern(query, hit.Kind, out ExactPattern pattern, out NumberKind effectiveKind))
                            continue;
                        if (blockReadable)
                        {
                            var sample = buffer.AsSpan((int)(hit.Address - hit.Block), pattern.Length);
                            if (pattern.Matches(sample, effectiveKind)
                                && !Add(hit with { Kind = effectiveKind, Time = blockTime, PreviousIndex = index }, sample)) { PublishProgress(force: true); return; }
                            continue;
                        }

                        // Another page in the original block can become unreadable between searches.
                        // A hit that was already read at its exact width has no smaller valid read.
                        if (group.Key.Length == pattern.Length) continue;
                        token.ThrowIfCancellationRequested();
                        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                        bool readable = memory.Read(hit.Address, buffer, pattern.Length);
                        double readTime = clock.Elapsed.TotalSeconds;
                        if (!readable) RecordFailedSearchRead(pattern.Length);
                        await ReadPace(pattern.Length);
                        if (readable && pattern.Matches(buffer.AsSpan(0, pattern.Length), effectiveKind)
                            && !Add(new(hit.Address, hit.Address, pattern.Length, effectiveKind, readTime, index), buffer.AsSpan(0, pattern.Length)))
                        {
                            PublishProgress(force: true);
                            return;
                        }
                    }
                    PublishProgress(group.Key.Length);
                }
            }
            void PublishResults()
            {
                token.ThrowIfCancellationRequested();
                exactProgress = new(scannedBytes, totalBytes ?? scannedBytes, clock.Elapsed - started);
                if (automatic && baseline != null && found.Count == 0)
                {
                    RestoreExactBaseline(baseline);
                    status = "画面新读数与原候选没有交集，已保留上一次结果。请核对单位或手动筛选。";
                    return;
                }
                if (baseline != null)
                {
                    exactUndoHistory.Add(baseline);
                    if (exactUndoHistory.Count > MaxUndoScanDepth) exactUndoHistory.RemoveAt(0);
                }
                exactHits=found;exactActualBits=actualBits;exactRawValue=query.Raw;exactComplete=true;exactSearching=false;exactMatchCount=found.Count;
                int remaining = options.MaxCandidates - candidates.Count;
                int visibleCount = Math.Min(found.Count, Math.Min(options.MaxCandidates, options.MaxTracked));
                for (int index = 0; index < visibleCount; index++)
                {
                    var hit = found[index];
                    var id=Key(hit.Address,hit.Kind);
                    if (candidates.TryGetValue(id, out var existing))
                    {
                        if (existing.RequiresReconfirmation)
                        {
                            // The matching block may have been read long before this result was published.
                            var bytes = new byte[Numbers.Size(existing.Kind)];
                            Interlocked.Add(ref readBytes, bytes.Length);
                            if (memory.Read(existing.Address, bytes, bytes.Length))
                                Observe(existing, bytes, clock.Elapsed.TotalSeconds);
                            else
                            {
                                Interlocked.Increment(ref failures);
                                if (!memory.IsAlive) return;
                                InvalidateCandidateRead(existing);
                            }
                        }
                        exactDisplayedIds!.Add(id);
                        continue;
                    }
                    if (remaining <= 0) continue;
                    remaining--;
                    var actual = actualBits is null
                        ? (patterns.TryGetValue(hit.Kind, out var matchedPat) ? matchedPat.Bytes : query.Packed16!.Value.Pattern.Bytes)
                        : StoredBytes(actualBits[index], hit.Kind);
                    var candidate=new Candidate{Id=id,Address=hit.Address,Kind=hit.Kind,Name="数值匹配 · 待验证",Evidence=$"{query.Evidence}；尚未确认玩家属性"};
                    if(hit.PreviousIndex >= 0)
                    {
                        var previousHit = baseline!.Hits[hit.PreviousIndex];
                        var before = baseline.ActualBits is null ? EncodeExactValue(baseline.Raw, hit.Kind)
                            : StoredBytes(baseline.ActualBits[hit.PreviousIndex], hit.Kind);
                        candidate.LastBytes=before;candidate.LastRead=previousHit.Time;
                        string beforeText = Numbers.Format(before, hit.Kind);
                        candidate.History.Add(new(previousHit.Time,beforeText,Numbers.Decode(before,hit.Kind)));
                        candidate.Evidence=$"两次实际采样：{beforeText} → {Numbers.Format(actual, hit.Kind)}；仍需验证游戏效果";
                    }
                    Observe(candidate,actual,hit.Time);candidates.Add(id,candidate);
                    exactDisplayedIds!.Add(id);
                }
                status=$"数值查找完成：{found.Count} 项（展示 {exactDisplayedIds!.Count} 项）；再变化一次后填新值，点缩小结果";
                if (incompleteCoverage) status += " · 部分扫描范围未读到";
            }
            lock (gate)
            {
                if (!memory.IsAlive) return;
                PublishResults();
            }
            // Keep room for new exact matches even when many confirmed rows are retained.
            var preference = TrackingPriority.ExactConfirmed;
            while(!token.IsCancellationRequested)
            {
                lock(gate)
                {
                    if (!Track(clock.Elapsed.TotalSeconds, preference)) break;
                }
                preference = preference == TrackingPriority.ExactConfirmed
                    ? TrackingPriority.ExactMatches : TrackingPriority.ExactConfirmed;
                await Task.Delay(500,token);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            lock (gate)
            {
                if (!exactComplete && baseline != null && !disposed && memory.IsAlive)
                {
                    RestoreExactBaseline(baseline);
                    exactVisited = baseline.VisitedBytes;
                    exactProgress = baseline.Progress;
                    readBytes = baseline.ReadBytes;
                    failures = baseline.Failures;
                    status = $"已取消本轮缩小，已恢复上一轮 {baseline.Hits.Count} 项结果。";
                }
                else if (!exactComplete)
                {
                    exactProgress = new(scannedBytes, totalBytes, clock.Elapsed - started);
                    status = "数值查找已取消；未完成的结果不能用于缩小";
                }
            }
        }
        catch(Exception ex){lock(gate){exactComplete=false;status="数值查找停止："+ex.Message;}}
        finally
        {
            lock(gate)
            {
                if (!memory.IsAlive) RetireExactSearch();
                running = false;
                exactSearching = false;
                bisectFrozenBytes.Clear();
                foreach (var c in candidates.Values) c.LockedBytes = null;
            }
        }
    }

    void RestoreExactBaseline(ExactBaseline baseline)
    {
        foreach (var candidate in baseline.UnconfirmedCandidates)
        {
            if (candidates.Count >= options.MaxCandidates) break;
            candidates.TryAdd(candidate.Id, candidate);
        }
        exactHits = baseline.Hits;
        exactActualBits = baseline.ActualBits;
        exactRawValue = baseline.Raw;
        exactDisplayedIds = baseline.DisplayedIds;
        exactMatchCount = baseline.Hits.Count;
        exactComplete = true;
        exactSearching = false;
    }
}
