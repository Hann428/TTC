using System.Globalization;

namespace CheatL.Core;

public sealed partial class Scanner
{
    sealed record UnknownSnapshotRegion(ulong BaseAddress, long FileOffset, int Length, int SlotCount, byte[]? ActiveBitmask);

    sealed class UnknownSnapshotState : IDisposable
    {
        public required string FilePath { get; set; }
        public required NumberKind Kind { get; init; }
        public required int Alignment { get; init; }
        public required List<UnknownSnapshotRegion> Regions { get; init; }
        public long TotalBytes { get; set; }
        public long RemainingSlots { get; set; }
        public long FileLength { get; init; }
        public long Masks { get; init; }

        public void Dispose()
        {
            try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
        }
    }

    UnknownSnapshotState? unknownSnapshot;
    readonly List<(UnknownSnapshotState Snapshot, int Count, ExactScanProgress? Progress)> unknownUndo = [];
    const long MaxSnapshotStorage = 8L << 30;
    const long MaskBudget = 64L << 20;
    const long HistoryBudget = 48L << 20;
    const int RegionLimit = 65536;

    // Exact-search callers keep their original hit-list depth. The UI also sees disk-backed steps.
    public int ScanStepDepth
    {
        get { lock (gate) return Math.Min(MaxUndoScanDepth, exactUndoHistory.Count + unknownUndo.Count); }
    }

    public bool CanUndoScanStep
    {
        get { lock (gate) return !disposed && !exactSearching && ScanStepDepth > 0 &&
            bisectFrozenBytes.Count == 0 && !candidates.Values.Any(c => c.LockedBytes != null); }
    }

    static byte[] ReserveMask(int bytes, ref long total)
    {
        if (Interlocked.Add(ref total, bytes) > MaskBudget)
            throw new InvalidDataException("筛选范围过大，请缩小范围后重试。");
        return new byte[bytes];
    }

    void TrimStepsLocked()
    {
        long used = 0, disk = 0;
        int keep = 0;
        for (int i = exactUndoHistory.Count - 1; i >= 0; i--)
        {
            var step = exactUndoHistory[i];
            used += 64L * step.Hits.Capacity + 8L * (step.ActualBits?.Capacity ?? 0)
                + 512L * step.UnconfirmedCandidates.Length + 128L * step.DisplayedIds.Count;
            if (used > HistoryBudget || keep >= MaxUndoScanDepth)
            {
                exactUndoHistory.RemoveRange(0, i + 1);
                used = HistoryBudget;
                break;
            }
            keep++;
        }
        for (int i = unknownUndo.Count - 1; i >= 0; i--)
        {
            var snapshot = unknownUndo[i].Snapshot;
            disk += snapshot.FileLength;
            used += snapshot.Masks + 128L * snapshot.Regions.Count;
            if (++keep <= MaxUndoScanDepth && used <= HistoryBudget && disk <= MaxSnapshotStorage) continue;
            for (int j = 0; j <= i; j++) unknownUndo[j].Snapshot.Dispose();
            unknownUndo.RemoveRange(0, i + 1);
            break;
        }
    }

    public bool HasUnknownInitialSnapshot
    {
        get { lock (gate) return unknownSnapshot != null; }
    }

    public bool HasActiveScanForCompareRefine
    {
        get { lock (gate) return !exactSearching && (unknownSnapshot != null || (exactComplete && (exactHits != null || exactSpill != null) && !exactOverflow)); }
    }

    void ClearUnknownSnapshotLocked()
    {
        unknownSnapshot?.Dispose();
        unknownSnapshot = null;
        foreach (var prev in unknownUndo) prev.Snapshot.Dispose();
        unknownUndo.Clear();
    }

    internal static bool TryParseRangeBounds(string text, out double lower, out double upper)
    {
        lower = upper = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string[]? parts = null;
        if (text.Contains("..", StringComparison.Ordinal))
            parts = text.Split("..", 2, StringSplitOptions.TrimEntries);
        else if (text.Contains('~'))
            parts = text.Split('~', 2, StringSplitOptions.TrimEntries);
        else if (text.Contains('～'))
            parts = text.Split('～', 2, StringSplitOptions.TrimEntries);
        if (parts is not [var a, var b] || a.Length == 0 || b.Length == 0) return false;
        if (!double.TryParse(a, NumberStyles.Float, CultureInfo.InvariantCulture, out double v1) || !double.IsFinite(v1)) return false;
        if (!double.TryParse(b, NumberStyles.Float, CultureInfo.InvariantCulture, out double v2) || !double.IsFinite(v2)) return false;
        lower = Math.Min(v1, v2);
        upper = Math.Max(v1, v2);
        return true;
    }

    /// <summary>
    /// Restores the immediately preceding scan step (hits, actual bits, and displayed candidates)
    /// without re-scanning process memory.
    /// </summary>
    public bool UndoLastScan()
    {
        if (!lifecycle.Wait(0)) return false;
        try
        {
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(disposed, this);
                if (!CanUndoScanStep || !memory.IsAlive) return false;
                TrimStepsLocked();
                if (exactUndoHistory.Count > 0)
                {
                    var prev = exactUndoHistory[^1];
                    exactUndoHistory.RemoveAt(exactUndoHistory.Count - 1);
                    ClearUnconfirmedCandidates();
                    RestoreExactBaseline(prev);
                    exactProgress = prev.Progress;
                    exactVisited = prev.VisitedBytes;
                    readBytes = prev.ReadBytes;
                    failures = prev.Failures;
                }
                else if (unknownUndo.Count > 0)
                {
                    var prev = unknownUndo[^1];
                    try
                    {
                        if (new FileInfo(prev.Snapshot.FilePath).Length != prev.Snapshot.FileLength) return false;
                    }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
                    unknownUndo.RemoveAt(unknownUndo.Count - 1);
                    unknownSnapshot?.Dispose();
                    unknownSnapshot = prev.Snapshot;
                    ClearUnconfirmedCandidates();
                    exactDisplayedIds = [];
                    exactHits = null;
                    exactActualBits = null;
                    exactRawValue = "";
                    exactMatchCount = prev.Count;
                    exactProgress = prev.Progress;
                    exactComplete = true;
                    exactOverflow = false;
                    exactKind = prev.Snapshot.Kind;
                }
                else return false;
                status = $"已撤销上一步筛选，还可撤销 {ScanStepDepth} 步。";
                return true;
            }
        }
        finally { lifecycle.Release(); }
    }

    /// <summary>
    /// Full-process streamed Unknown Initial Value scan backed by a temporary disk snapshot
    /// with bounded chunks and masks. Files are retired on eviction, reset or disposal.
    /// </summary>
    public async Task StartUnknownInitialScanAsync(
        NumberKind kind,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken startCancellation = default)
    {
        await lifecycle.WaitAsync(startCancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            lock (gate)
            {
                RequireExactSearchReady(refine: false);
            }
            await StopScanWorkerOnlyAsync();
            startCancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                RequireExactSearchReady(refine: false);
                ClearUnknownSnapshotLocked();
                exactUndoHistory.Clear();
                ClearUnconfirmedCandidates();
                exactHits = null;
                exactActualBits = null;
                exactDisplayedIds = [];
                exactComplete = false;
                exactOverflow = false;
                exactTruncated = false;
                exactQueryKind = ExactQueryKind.UnknownInitial;
                exactVisited = 0;
                exactMatchCount = 0;
                exactKind = kind;
                exactProgress = new(0, null, TimeSpan.Zero);
                trackingStarted = nextReadDue = clock.Elapsed.TotalSeconds;
                readBytes = failures = snapshotBytes = 0;
                running = true;
                discoveryOpen = false;
                exactSearching = true;
                status = $"正在建立全进程未知初值快照（{kind}）· 低内存流式写入，可随时停止…";
            }

            StartWorker(token => RunUnknownInitialCaptureAsync(kind, scope, token));
        }
        finally { lifecycle.Release(); }
    }

    async Task RunUnknownInitialCaptureAsync(NumberKind kind, IReadOnlyList<MemoryRegion>? scope, CancellationToken token)
    {
        const int UnknownChunkSize = 1024 * 1024; // 1 MiB chunks for optimal multi-core load balancing & <= 8 MiB RAM
        string tempDir = Path.Combine(Path.GetTempPath(), "CheatL-Scan");
        string snapFile = Path.Combine(tempDir, $"snap_{Guid.NewGuid():N}.bin");
        int elemSize = Numbers.Size(kind);
        int alignment = Math.Min(elemSize, DefaultExactAlignment);
        var started = clock.Elapsed;
        long totalWritten = 0;
        long totalSlots = 0;
        var recordedRegions = new List<UnknownSnapshotRegion>(1024);
        bool published = false;

        try
        {
            Directory.CreateDirectory(tempDir);
            IEnumerable<MemoryRegion> available = scope != null ? scope : (memory is NativeMemorySource native
                ? native.FastExactRegions(UnknownChunkSize)
                : CoalesceRegions(memory.Regions(), UnknownChunkSize, token));
            var baseRegions = new List<MemoryRegion>();
            long plannedBytes = 0, masks = 0;
            foreach (var region in available)
            {
                token.ThrowIfCancellationRequested();
                if (region.Length < elemSize) continue;
                if (region.Address > ulong.MaxValue - (ulong)region.Length ||
                    (plannedBytes += region.Length) > MaxSnapshotStorage) throw new InvalidDataException("扫描范围过大。");
                for (int offset = 0; offset < region.Length;)
                {
                    if (baseRegions.Count >= RegionLimit) throw new InvalidDataException("扫描区域过多。");
                    int size = Math.Min(UnknownChunkSize, region.Length - offset);
                    if (size >= elemSize) baseRegions.Add(new(region.Address + (ulong)offset, size));
                    offset += size;
                }
            }

            // Preserve chunk-boundary seam slots for 8-byte Int64/Float64 values aligned to 4 bytes
            var regions = new List<MemoryRegion>(baseRegions.Count + 64);
            for (int i = 0; i < baseRegions.Count; i++)
            {
                var cur = baseRegions[i];
                if (elemSize > alignment && i > 0)
                {
                    var prev = baseRegions[i - 1];
                    if (prev.Address + (ulong)prev.Length == cur.Address && prev.Length >= alignment && cur.Length >= elemSize - alignment)
                        regions.Add(new MemoryRegion(cur.Address - (ulong)alignment, elemSize));
                }
                regions.Add(cur);
            }

            var fileOffsets = new long[regions.Count];
            long planned = 0;
            for (int i = 0; i < regions.Count; i++)
            {
                fileOffsets[i] = planned;
                planned += regions[i].Length;
            }

            var captured = new UnknownSnapshotRegion?[regions.Count];
            int maxDegree = regions.Count >= 4 ? Math.Clamp(Environment.ProcessorCount, 2, 8) : 1;

            using (var handle = File.OpenHandle(snapFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess, preallocationSize: planned))
            {
                long writtenAtomic = 0;
                long lastTick = Environment.TickCount64;

                Parallel.For(
                    0,
                    regions.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = token },
                    () => new byte[UnknownChunkSize],
                    (i, loopState, localBuf) =>
                    {
                        if (!memory.IsAlive) { loopState.Stop(); return localBuf; }
                        var reg = regions[i];
                        if (reg.Length > localBuf.Length) localBuf = new byte[reg.Length];
                        if (!ReadRegionWithPageFallback(memory, reg.Address, localBuf, reg.Length, out bool[]? readablePages))
                        {
                            Interlocked.Increment(ref failures);
                            return localBuf;
                        }
                        if (readablePages != null) Interlocked.Increment(ref failures);
                        RandomAccess.Write(handle, localBuf.AsSpan(0, reg.Length), fileOffsets[i]);
                        int slots = ((reg.Length - elemSize) / alignment) + 1;
                        byte[]? initMask = readablePages != null ? BuildReadableSlotMask(readablePages, reg.Address, slots, alignment, elemSize) : null;
                        if (initMask != null && Interlocked.Add(ref masks,initMask.Length)>MaskBudget)
                            throw new InvalidDataException("初始快照超过预算。");
                        captured[i] = new UnknownSnapshotRegion(reg.Address, fileOffsets[i], reg.Length, slots, initMask);
                        long curWritten = Interlocked.Add(ref writtenAtomic, reg.Length);
                        Interlocked.Add(ref exactVisited, reg.Length);
                        Interlocked.Add(ref readBytes, reg.Length);

                        long nowTick = Environment.TickCount64;
                        long prevTick = Volatile.Read(ref lastTick);
                        if (nowTick - prevTick >= 120 && Interlocked.CompareExchange(ref lastTick, nowTick, prevTick) == prevTick)
                        {
                            lock (gate)
                            {
                                exactProgress = new(curWritten, planned, clock.Elapsed - started);
                                status = $"全进程初值快照中（{kind}）· 已采 {curWritten / 1048576.0:F1} MiB · 可随时停止";
                            }
                        }
                        return localBuf;
                    },
                    _ => { });

                if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                for (int i = 0; i < captured.Length; i++)
                {
                    if (captured[i] is { } rec)
                    {
                        recordedRegions.Add(rec);
                        totalWritten += rec.Length;
                        totalSlots += rec.SlotCount;
                    }
                }
            }

            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!memory.IsAlive) { try { File.Delete(snapFile); } catch { } return; }
                unknownSnapshot = new UnknownSnapshotState
                {
                    FilePath = snapFile,
                    Kind = kind,
                    Alignment = alignment,
                    Regions = recordedRegions,
                    TotalBytes = totalWritten,
                    FileLength = new FileInfo(snapFile).Length, Masks = masks,
                    RemainingSlots = totalSlots
                };
                exactProgress = new(totalWritten, totalWritten, clock.Elapsed - started);
                exactComplete = true;
                exactSearching = false;
                published = true;
                status = $"全进程未知初值已就绪（{kind} · {totalWritten / 1048576.0:F1} MiB）· 回游戏让数值变化后点「变大 ↑ / 变小 ↓ / 已变动 / 未变 =」";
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
            {
                try { File.Delete(snapFile); } catch { }
                lock (gate) { exactSearching = false; status = "全进程初值快照已中止。"; }
            }
        }
        catch (Exception ex)
        {
            if (!published)
            {
                try { File.Delete(snapFile); } catch { }
                lock (gate) { exactComplete = false; exactSearching = false; status = "全进程初值快照失败：" + ex.Message; }
            }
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

    /// <summary>
    /// Refines either an active Full-Process Unknown Snapshot OR an active exact/range candidate list
    /// using any CE comparison operator (Exact, Between, Increased, Decreased, Changed, Unchanged, IncreasedBy, DecreasedBy).
    /// </summary>
    public async Task RefineByCompareAsync(
        ScanCompareMode mode,
        string? arg1 = null,
        string? arg2 = null,
        CancellationToken startCancellation = default)
    {
        await lifecycle.WaitAsync(startCancellation);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            double param1 = 0, param2 = 0;
            if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
            ParseCompareArgs(mode, arg1, arg2, out param1, out param2);

            bool fromUnknown;
            ExactScanProgress? before;
            ExactBaseline? baseline = null;
            lock (gate)
            {
                if (!memory.IsAlive) { RetireExactSearch(); throw new InvalidOperationException(status); }
                if (exactSearching) throw new InvalidOperationException("正在查找；请等待结束或先停止扫描。");

                before = exactProgress;
                fromUnknown = unknownSnapshot != null;
                if (!fromUnknown && (!exactComplete || (exactHits == null && exactSpill == null) || exactOverflow))
                    throw new InvalidOperationException("请先执行一次「新建查找」或「全进程未知初值」，再按条件缩窄。");

                if (!fromUnknown)
                {
                    exactSpill?.AddRef();
                    baseline = new(exactHits ?? [], exactActualBits, exactRawValue, exactVisited, readBytes, failures, exactDisplayedIds ?? [],
                        candidates.Values.Where(c => !c.Confirmed && (exactDisplayedIds?.Contains(c.Id) == true)).ToArray(), exactProgress, exactSpill);
                    ClearExactSpillLocked();
                }
            }

            await StopScanWorkerOnlyAsync();
            startCancellation.ThrowIfCancellationRequested();

            lock (gate)
            {
                exactSearching = true;
                exactComplete = false;
                running = true;
                discoveryOpen = false;
                exactOverflow = false;
                exactProgress = new(0, null, TimeSpan.Zero);
                status = $"正在按「{FormatCompareModeLabel(mode)}」缩窄候选…";
            }

            if (fromUnknown)
                StartWorker(token => RunUnknownSnapshotRefineAsync(mode, param1, param2, before, token));
            else
                StartWorker(token => RunHitListCompareRefineAsync(baseline!, mode, param1, param2, token));
        }
        finally { lifecycle.Release(); }
    }

    async Task RunUnknownSnapshotRefineAsync(ScanCompareMode mode, double arg1, double arg2, ExactScanProgress? before, CancellationToken token)
    {
        UnknownSnapshotState? snap;
        lock (gate) snap = unknownSnapshot;
        if (snap is null) { lock (gate) exactSearching = false; return; }

        int elemSize = Numbers.Size(snap.Kind);
        int alignment = snap.Alignment;
        var started = clock.Elapsed;
        long scannedAtomic = 0;
        var found = new List<ExactHit>(Math.Min(ExactLimit, 16384));
        var actualBits = new List<ulong>(Math.Min(ExactLimit, 16384));
        var nextRegions = new List<UnknownSnapshotRegion>(snap.Regions.Count);
        var preOverflowRegions = new List<(int RegionIndex, List<int> HitSlots)>();
        bool exceededCap = false;
        long totalMatches = 0;
        bool published = false;
        bool skipUnchangedFast = mode is ScanCompareMode.Increased or ScanCompareMode.Decreased
            or ScanCompareMode.Changed or ScanCompareMode.IncreasedBy or ScanCompareMode.DecreasedBy;
        int maxDegree = snap.Regions.Count >= 4 ? Math.Clamp(Environment.ProcessorCount, 2, 8) : 1;
        var mergeLock = new object();

        string nextSnapFile = Path.Combine(Path.GetDirectoryName(snap.FilePath) ?? Path.Combine(Path.GetTempPath(), "CheatL-Scan"), $"snap_{Guid.NewGuid():N}.bin");
        bool createdNextSnap = false;
        long nextWrittenBytes = 0, newMasks = 0;
        Microsoft.Win32.SafeHandles.SafeFileHandle? nextHandle = null;
        int pageCheckBytes = 4096 + Math.Max(0, elemSize - alignment);

        try
        {
            using (var readHandle = File.OpenHandle(snap.FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, FileOptions.RandomAccess))
            {
                long lastTick = Environment.TickCount64;
                int initBufLen = Math.Min(Math.Max(1024 * 1024, snap.Regions.Count > 0 ? snap.Regions.Max(r => r.Length) : 65536), 2 * 1024 * 1024);

                Parallel.For(
                    0,
                    snap.Regions.Count,
                    new ParallelOptions { MaxDegreeOfParallelism = maxDegree, CancellationToken = token },
                    () => (Old: new byte[initBufLen], Live: new byte[initBufLen], Slots: new List<int>(256)),
                    (rIdx, loopState, local) =>
                    {
                        if (!memory.IsAlive) { loopState.Stop(); return local; }
                        var reg = snap.Regions[rIdx];
                        if (reg.Length > local.Old.Length)
                        {
                            local = (new byte[reg.Length], new byte[reg.Length], local.Slots);
                        }

                        int got = ReadRandomAccessExactlyOrLess(readHandle, local.Old.AsSpan(0, reg.Length), reg.FileOffset);
                        if (got < reg.Length) throw new InvalidDataException("快照不完整。");
                        if (!ReadRegionWithPageFallback(memory, reg.BaseAddress, local.Live, reg.Length, out bool[]? readablePages))
                        {
                            Interlocked.Increment(ref failures);
                            return local;
                        }
                        if (readablePages != null) Interlocked.Increment(ref failures);
                        double readTime = clock.Elapsed.TotalSeconds;
                        long curScanned = Interlocked.Add(ref scannedAtomic, reg.Length);
                        Interlocked.Add(ref exactVisited, reg.Length);
                        Interlocked.Add(ref readBytes, reg.Length);

                        var oldSpan = local.Old.AsSpan(0, reg.Length);
                        var liveSpan = local.Live.AsSpan(0, reg.Length);
                        byte[]? prevMask = reg.ActiveBitmask;

                        // Fast-path 1: Entire region (up to 1 MiB) unchanged -> single AVX2 SequenceEqual skips in ~20 us!
                        if (readablePages == null && skipUnchangedFast && prevMask == null && oldSpan.SequenceEqual(liveSpan))
                        {
                            MaybePublishUnknownRefineProgress(ref lastTick, curScanned, snap.TotalBytes, Volatile.Read(ref totalMatches), mode, started);
                            return local;
                        }

                        local.Slots.Clear();
                        int pageSlots = 4096 / alignment;
                        int slot = 0;
                        while (slot < reg.SlotCount)
                        {
                            if ((slot & 8191) == 0) token.ThrowIfCancellationRequested();

                            // Fast-path 2: 4 KiB page-level AVX2 skip (extended by elemSize-alignment so 8B values straddling 4 KiB seams are never missed!)
                            if (readablePages == null && skipUnchangedFast && prevMask == null && (slot % pageSlots) == 0)
                            {
                                int pageOff = slot * alignment;
                                if (slot + pageSlots <= reg.SlotCount && pageOff + pageCheckBytes <= reg.Length
                                    && oldSpan.Slice(pageOff, pageCheckBytes).SequenceEqual(liveSpan.Slice(pageOff, pageCheckBytes)))
                                {
                                    slot += pageSlots;
                                    continue;
                                }
                            }

                            if (prevMask != null && (prevMask[slot >> 3] & (1 << (slot & 7))) == 0) { slot++; continue; }

                            int byteOff = slot * alignment;
                            if (readablePages != null && !IsSpanReadable(readablePages, reg.BaseAddress, byteOff, elemSize)) { slot++; continue; }
                            var prevElem = oldSpan.Slice(byteOff, elemSize);
                            var currElem = liveSpan.Slice(byteOff, elemSize);
                            if (skipUnchangedFast && prevElem.SequenceEqual(currElem)) { slot++; continue; }
                            if (!MatchesCompare(prevElem, currElem, snap.Kind, mode, arg1, arg2)) { slot++; continue; }

                            local.Slots.Add(slot);
                            slot++;
                        }

                        if (local.Slots.Count > 0)
                        {
                            bool needBitmaskNow;
                            long destOffset = 0;
                            lock (mergeLock)
                            {
                                totalMatches += local.Slots.Count;
                                if (!exceededCap && found.Count + local.Slots.Count <= ExactLimit)
                                {
                                    foreach (int hitSlot in local.Slots)
                                    {
                                        int byteOff = hitSlot * alignment;
                                        found.Add(MakeFastHit(reg.BaseAddress, reg.Length, byteOff, snap.Kind, readTime));
                                        actualBits.Add(PackSampleBits(liveSpan.Slice(byteOff, elemSize)));
                                    }
                                    preOverflowRegions.Add((rIdx, new List<int>(local.Slots)));
                                    needBitmaskNow = false;
                                }
                                else
                                {
                                    if (!exceededCap)
                                    {
                                        exceededCap = true;
                                        found.Clear();
                                        actualBits.Clear();
                                        nextHandle = File.OpenHandle(nextSnapFile, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, FileOptions.RandomAccess);
                                        createdNextSnap = true;
                                    }
                                    destOffset = nextWrittenBytes;
                                    nextWrittenBytes += reg.Length;
                                    needBitmaskNow = true;
                                }
                            }

                            if (needBitmaskNow)
                            {
                                var nextMask = ReserveMask((reg.SlotCount + 7) >> 3, ref newMasks);
                                foreach (int hitSlot in local.Slots)
                                    nextMask[hitSlot >> 3] |= (byte)(1 << (hitSlot & 7));
                                RandomAccess.Write(nextHandle!, liveSpan, destOffset);
                                lock (mergeLock) nextRegions.Add(reg with { FileOffset = destOffset, ActiveBitmask = nextMask });
                            }
                        }

                        MaybePublishUnknownRefineProgress(ref lastTick, curScanned, snap.TotalBytes, Volatile.Read(ref totalMatches), mode, started);
                        return local;
                    },
                    _ => { });

                if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");

                // If overflow triggered mid-run, backfill bitmasks & live snapshots into the fresh temp snapshot file (never mutating snap.FilePath in-place!)
                if (exceededCap)
                {
                    if (preOverflowRegions.Count > 0)
                    {
                        var liveBackfill = new byte[initBufLen];
                        foreach (var (rIdx, hitSlots) in preOverflowRegions)
                        {
                            token.ThrowIfCancellationRequested();
                            var reg = snap.Regions[rIdx];
                            if (reg.Length > liveBackfill.Length) liveBackfill = new byte[reg.Length];
                            if (!ReadRegionWithPageFallback(memory, reg.BaseAddress, liveBackfill, reg.Length, out bool[]? backfillPages))
                            {
                                totalMatches -= hitSlots.Count;
                                continue;
                            }
                            long destOffset = nextWrittenBytes;
                            nextWrittenBytes += reg.Length;
                            RandomAccess.Write(nextHandle!, liveBackfill.AsSpan(0, reg.Length), destOffset);
                            var mask = ReserveMask((reg.SlotCount + 7) >> 3, ref newMasks);
                            int keptSlots = 0;
                            foreach (int hitSlot in hitSlots)
                            {
                                if (backfillPages != null && !IsSpanReadable(backfillPages, reg.BaseAddress, hitSlot * alignment, elemSize))
                                    continue;
                                mask[hitSlot >> 3] |= (byte)(1 << (hitSlot & 7));
                                keptSlots++;
                            }
                            if (keptSlots < hitSlots.Count)
                                totalMatches -= (hitSlots.Count - keptSlots);
                            if (keptSlots > 0)
                                nextRegions.Add(reg with { FileOffset = destOffset, ActiveBitmask = mask });
                        }
                    }
                    nextRegions.Sort((a, b) => a.BaseAddress.CompareTo(b.BaseAddress));
                }
                else if (found.Count > 1)
                {
                    // Keep deterministic address order for exact hit handoff
                    var order = Enumerable.Range(0, found.Count).OrderBy(idx => found[idx].Address).ToArray();
                    var sortedFound = new List<ExactHit>(found.Count);
                    var sortedBits = new List<ulong>(actualBits.Count);
                    foreach (int idx in order) { sortedFound.Add(found[idx]); sortedBits.Add(actualBits[idx]); }
                    found = sortedFound;
                    actualBits = sortedBits;
                }
            }

            nextHandle?.Dispose();
            nextHandle = null;

            long scanned = scannedAtomic;
            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!memory.IsAlive || !ReferenceEquals(unknownSnapshot, snap)) return;
                unknownUndo.Add((snap, exactMatchCount, before));
                TrimStepsLocked();
                unknownSnapshot = null;
                exactProgress = new(scanned, snap.TotalBytes, clock.Elapsed - started);
                if (exceededCap)
                {
                    unknownSnapshot = new UnknownSnapshotState
                    {
                        FilePath = nextSnapFile, Kind = snap.Kind, Alignment = alignment, Regions = nextRegions,
                        TotalBytes = nextWrittenBytes, FileLength = nextWrittenBytes, Masks = newMasks,
                        RemainingSlots = Math.Max(0, totalMatches)
                    };
                    createdNextSnap = false;
                    exactMatchCount = (int)Math.Min(Math.Max(0, totalMatches), int.MaxValue);
                    exactComplete = true;
                    exactSearching = false;
                    published = true;
                    status = $"全进程缩窄剩余 {unknownSnapshot.RemainingSlots:N0} 项（已更新快照）· 请再让数值变化一次后继续点「变大 ↑ / 变小 ↓ / 未变 =」";
                }
                else
                {

                    ClearUnconfirmedCandidates();
                    exactDisplayedIds = [];
                    exactHits = found;
                    exactActualBits = actualBits;
                    exactRawValue = FormatCompareModeLabel(mode);
                    exactComplete = true;
                    exactSearching = false;
                    published = true;
                    exactMatchCount = found.Count;
                    PopulateExactCandidatesLocked(found, actualBits, null, $"全进程未知缩窄（{FormatCompareModeLabel(mode)}）");
                    status = $"全进程缩窄完成：{found.Count} 项（展示 {exactDisplayedIds.Count} 项）；可继续缩窄、二分试冻或试写 (+1)";
                }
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
                lock (gate) { exactSearching = false; exactProgress = before; exactComplete = unknownSnapshot != null; status = "未知初值缩窄已取消，快照已保留。"; }
        }
        catch (Exception ex)
        {
            if (!published)
                lock (gate) { exactSearching = false; exactProgress = before; exactComplete = unknownSnapshot != null; status = "未知初值缩窄失败：" + ex.Message; }
        }
        finally
        {
            nextHandle?.Dispose();
            if (createdNextSnap) { try { File.Delete(nextSnapFile); } catch { } }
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

    async Task RunHitListCompareRefineAsync(ExactBaseline baseline, ScanCompareMode mode, double arg1, double arg2, CancellationToken token)
    {
        var previous = baseline.Hits;
        var prevBits = baseline.ActualBits;
        var prevSpill = baseline.SpillFile;
        var found = new List<ExactHit>(Math.Min(Math.Max(previous.Count, 1024), 16384));
        var actualBits = new List<ulong>(Math.Min(Math.Max(previous.Count, 1024), 16384));
        ExactHitSpillWriter? nextSpill = null;
        var started = clock.Elapsed;
        long scanned = 0;
        long totalBytes = 0;
        bool published = false;

        try
        {
            if (prevSpill != null)
            {
                totalBytes = prevSpill.Count * 4L;
                RunSpilledCompareRefine(prevSpill, mode, arg1, arg2, found, actualBits, ref nextSpill, ref scanned, started, token);
                if (exactOverflow) return;
            }
            else
            {
            var groups = Enumerable.Range(0, previous.Count)
                .GroupBy(idx => (previous[idx].Block, previous[idx].Length))
                .ToArray();
            totalBytes = groups.Sum(g => (long)g.Key.Length);
            var buf = new byte[Math.Max(FastExactChunkSize, 65536)];
            var currArr = new byte[8];

            foreach (var grp in groups)
            {
                token.ThrowIfCancellationRequested();
                if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                if (grp.Key.Length > buf.Length) buf = new byte[grp.Key.Length];
                bool blockOk = memory.Read(grp.Key.Block, buf, grp.Key.Length);
                double readTime = clock.Elapsed.TotalSeconds;
                scanned += grp.Key.Length;
                Interlocked.Add(ref exactVisited, grp.Key.Length);
                Interlocked.Add(ref readBytes, grp.Key.Length);
                if (!blockOk) Interlocked.Increment(ref failures);

                foreach (int idx in grp)
                {
                    token.ThrowIfCancellationRequested();
                    var hit = previous[idx];
                    int elemSize = Numbers.Size(hit.Kind);
                    Span<byte> currSpan = currArr.AsSpan(0, elemSize);
                    if (blockOk && hit.Address >= grp.Key.Block && (long)(hit.Address - grp.Key.Block) + elemSize <= grp.Key.Length)
                    {
                        buf.AsSpan((int)(hit.Address - grp.Key.Block), elemSize).CopyTo(currSpan);
                    }
                    else
                    {
                        if (!memory.Read(hit.Address, currArr, elemSize)) continue;
                    }

                    ReadOnlySpan<byte> prevSpan = prevBits != null && idx < prevBits.Count
                        ? UnpackSampleBits(prevBits[idx], elemSize)
                        : EncodeExactValue(baseline.Raw, hit.Kind);

                    if (!MatchesCompare(prevSpan, currSpan, hit.Kind, mode, arg1, arg2)) continue;
                    found.Add(hit with { Time = readTime, PreviousIndex = idx });
                    actualBits.Add(PackSampleBits(currSpan));
                }
            }
            }

            lock (gate)
            {
                token.ThrowIfCancellationRequested();
                if (!memory.IsAlive) return;
                exactUndoHistory.Add(baseline);
                TrimStepsLocked();
                ClearUnconfirmedCandidates();
                var sealedSpill = nextSpill?.Seal();
                nextSpill = null;
                ClearExactSpillLocked();
                exactSpill = sealedSpill;
                exactDisplayedIds = [];
                exactHits = sealedSpill == null ? found : null;
                exactActualBits = sealedSpill == null ? actualBits : null;
                exactRawValue = FormatCompareModeLabel(mode);
                exactComplete = true;
                exactSearching = false;
                published = true;
                long totalCount = sealedSpill != null ? sealedSpill.Count : found.Count;
                exactMatchCount = (int)Math.Min(totalCount, int.MaxValue);
                exactProgress = new(scanned, totalBytes, clock.Elapsed - started);
                PopulateExactCandidatesLocked(found, actualBits, prevSpill == null ? baseline : null, $"条件缩窄（{FormatCompareModeLabel(mode)}）");
                status = sealedSpill != null
                    ? $"缩窄完成（{FormatCompareModeLabel(mode)}）：剩余 {sealedSpill.Count:N0} 项（展示前 {exactDisplayedIds.Count} 项）· 失误可点「撤销缩窄」"
                    : $"缩窄完成（{FormatCompareModeLabel(mode)}）：{found.Count:N0} 项（展示 {exactDisplayedIds.Count} 项）· 失误可点「撤销缩窄」";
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
                lock (gate)
                {
                    if (!disposed && memory.IsAlive) RestoreExactBaseline(baseline);
                    exactSearching = false;
                    status = "条件缩窄已取消，已恢复上一轮结果。";
                }
        }
        catch (Exception ex)
        {
            if (!published)
                lock (gate)
                {
                    if (!disposed && memory.IsAlive) RestoreExactBaseline(baseline);
                    exactSearching = false;
                    status = "条件缩窄停止：" + ex.Message;
                }
        }
        finally
        {
            nextSpill?.Dispose();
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

    void PopulateExactCandidatesLocked(List<ExactHit> found, List<ulong> actualBits, ExactBaseline? baseline, string evidenceLabel)
    {
        double publishNow = clock.Elapsed.TotalSeconds;
        int remaining = options.MaxCandidates - candidates.Count;
        int visibleCount = Math.Min(found.Count, Math.Min(options.MaxCandidates, options.MaxTracked));
        for (int i = 0; i < visibleCount; i++)
        {
            var hit = found[i];
            string id = Key(hit.Address, hit.Kind);
            if (candidates.ContainsKey(id))
            {
                exactDisplayedIds!.Add(id);
                continue;
            }
            if (remaining <= 0) continue;
            remaining--;
            int sz = Numbers.Size(hit.Kind);
            byte[] actual = UnpackSampleBits(actualBits[i], sz);
            var candidate = new Candidate
            {
                Id = id,
                Address = hit.Address,
                Kind = hit.Kind,
                Name = "数值匹配 · 待验证",
                Evidence = $"{evidenceLabel}；尚未确认玩家属性"
            };
            if (hit.PreviousIndex >= 0 && baseline?.ActualBits is { } pBits && hit.PreviousIndex < pBits.Count)
            {
                byte[] before = UnpackSampleBits(pBits[hit.PreviousIndex], sz);
                var prevHit = baseline.Hits[hit.PreviousIndex];
                candidate.LastBytes = before;
                candidate.LastRead = prevHit.Time;
                string beforeText = Numbers.Format(before, hit.Kind);
                candidate.History.Add(new(prevHit.Time, beforeText, Numbers.Decode(before, hit.Kind)));
                candidate.Evidence = $"两次采样：{beforeText} → {Numbers.Format(actual, hit.Kind)}；仍需验证游戏效果";
            }
            Observe(candidate, actual, publishNow);
            candidates.Add(id, candidate);
            exactDisplayedIds!.Add(id);
        }
    }

    /// <summary>
    /// Resolves a user-entered manual address or module+offset with optional multi-level pointer chain.
    /// Strictly read-only preview.
    /// </summary>
    public ManualAddressPreview ResolveManualAddress(string expression, IReadOnlyList<long>? pointerOffsets, NumberKind kind)
    {
        if (string.IsNullOrWhiteSpace(expression))
            return new(false, 0, "", "", "请输入十六进制地址或 模块名+偏移（例如 Game.exe+0x1A2B30）。");

        if (!TryParseBaseExpression(expression.Trim(), out ulong baseAddr, out string baseDesc, out string err))
            return new(false, 0, "", "", err);

        ulong liveAddr = baseAddr;
        if (pointerOffsets is { Count: > 0 })
        {
            var resolver = new DynamicAddressResolver(
                PointerSlotAddress: baseAddr,
                PointerWidthBytes: InferPointerWidthBytes(),
                MemberOffset: 0,
                MultiLevelOffsets: pointerOffsets);
            if (!resolver.TryResolve(memory, out liveAddr))
                return new(false, 0, "", baseDesc, "指针链当前无法解析（空指针或地址不可读）。");
        }

        var buf = new byte[Numbers.Size(kind)];
        if (!memory.Read(liveAddr, buf, buf.Length))
            return new(false, liveAddr, "", baseDesc, $"目标地址 0x{liveAddr:X} 当前不可读。");

        string val = Numbers.Format(buf, kind);
        string chainDesc = pointerOffsets is { Count: > 0 }
            ? $"{baseDesc} → {string.Join(" → ", pointerOffsets.Select(o => o >= 0 ? $"+0x{o:X}" : $"-0x{-o:X}"))}"
            : baseDesc;
        return new(true, liveAddr, val, $"{chainDesc} (0x{liveAddr:X})");
    }

    /// <summary>Bind only the last reviewed target. No write, lock or effect confirmation.</summary>
    public string PinConfirmedChain(PointerChainResult shown, NumberKind kind, string label)
    {
        // The user selected this precise target, not a future occupant of the chain.
        if (shown.LastStartTicks != memory.StartTicks || !memory.IsAlive) throw new InvalidOperationException();
        var relative = new QuickPointerPin(shown.ModuleName, shown.ModuleRva, shown.Offsets);
        var checkedRow = relative.Preview(this, kind);
        if (checkedRow.ResolvedTarget != shown.ResolvedTarget || shown.BaseExpression != checkedRow.BaseExpression)
            throw new InvalidOperationException();
        lock (gate)
        {
            if (!TryParseBaseExpression(checkedRow.BaseExpression, out ulong root, out _, out _))
                throw new InvalidOperationException();
            var resolver = new DynamicAddressResolver(root, InferPointerWidthBytes(), 0, MultiLevelOffsets:checkedRow.Offsets);
            if (!resolver.TryResolve(memory, out var live) || live != shown.ResolvedTarget || !memory.IsAlive)
                throw new InvalidOperationException();
            ObjectDisposedException.ThrowIf(disposed, this);
            var id = Key(live,kind);
            if (candidates.TryGetValue(id, out var prior))
            {
                if (prior.RequiresReconfirmation || prior.Invalid) throw new InvalidOperationException();
                if (prior.QuickPinBound && prior.DynamicResolver is { } old &&
                    old.PointerSlotAddress == root && old.MultiLevelOffsets?.SequenceEqual(checkedRow.Offsets) == true)
                    return prior.Id;
                if (prior.DynamicResolver != null || prior.LockedBytes != null || bisectFrozenBytes.ContainsKey(id))
                    throw new InvalidOperationException();
            }
            else if (candidates.Count >= options.MaxCandidates) throw new InvalidOperationException();

            // Fresh identity invalidates any stale draft. Pinning never asserts a successful write.
            var bytes = new byte[Numbers.Size(kind)];
            var candidate = new Candidate { Id=id, Address=live, Kind=kind, Name=label,
                Evidence=checkedRow.FullExpression, DynamicResolver=resolver, QuickPinBound=true,
                NumericPriority=Numbers.PreferredObservationPriority };
            if (!TryResolveCandidateAddress(candidate,out _) || !memory.Read(live,bytes,bytes.Length))
                throw new InvalidOperationException();
            ConfirmCandidate(candidate);
            candidate.LastBytes = bytes;
            candidate.LastRead = clock.Elapsed.TotalSeconds;
            candidates[id] = candidate;
            exactDisplayedIds?.Add(id);
            return id;
        }
    }

    /// <summary>
    /// Adds a user-specified static address or multi-level pointer entry directly into live Scanner tracking.
    /// </summary>
    public string AddManualAddressCandidate(string expression, IReadOnlyList<long>? pointerOffsets, NumberKind kind, string label)
    {
        var preview = ResolveManualAddress(expression, pointerOffsets, kind);
        if (!preview.Valid) throw new InvalidOperationException(preview.Error);
        TryParseBaseExpression(expression.Trim(), out ulong baseAddr, out _, out _);

        DynamicAddressResolver? resolver = pointerOffsets is { Count: > 0 }
            ? new DynamicAddressResolver(
                PointerSlotAddress: baseAddr,
                PointerWidthBytes: InferPointerWidthBytes(),
                MemberOffset: 0,
                MultiLevelOffsets: pointerOffsets.ToArray())
            : null;

        string cleanLabel = string.IsNullOrWhiteSpace(label) ? $"手动地址 0x{preview.ResolvedAddress:X}" : label.Trim();
        string id = PromoteAdaptiveField(preview.ResolvedAddress, kind, cleanLabel, $"手动添加：{preview.Summary}", resolver);
        lock (gate) exactDisplayedIds?.Add(id);
        return id;
    }

    /// <summary>
    /// Ensures the lightweight confirmed-candidate tracking loop is running so manually added
    /// addresses or pointers stay live-read and lockable even before any memory scan is run.
    /// </summary>
    public async Task EnsureConfirmedTrackingAsync(CancellationToken cancellationToken = default)
    {
        await lifecycle.WaitAsync(cancellationToken);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bool alreadyRunning;
            lock (gate)
            {
                if (!memory.IsAlive) return;
                alreadyRunning = running;
            }
            if (alreadyRunning) return;
            // Stop only any prior scan worker while keeping active user locks alive.
            await StopScanWorkerOnlyAsync();
            lock (gate)
            {
                if (disposed || !memory.IsAlive || running) return;
                running = true;
                exactComplete = true;
                exactSearching = false;
                exactDisplayedIds ??= [];
                foreach (var c in candidates.Values)
                    if (c.Confirmed) exactDisplayedIds.Add(c.Id);
            }
            StartWorker(async token =>
            {
                try
                {
                    while (!token.IsCancellationRequested)
                    {
                        lock (gate) { if (!Track(clock.Elapsed.TotalSeconds, TrackingPriority.ExactConfirmed)) break; }
                        await Task.Delay(500, token);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                catch (Exception ex)
                {
                    lock (gate) { status = "追踪异常已停止：" + ex.Message; }
                }
                finally
                {
                    lock (gate)
                    {
                        running = false;
                        bisectFrozenBytes.Clear();
                        if (!memory.IsAlive || disposed)
                        {
                            foreach (var c in candidates.Values) c.LockedBytes = null;
                            if (!memory.IsAlive) RetireExactSearch();
                        }
                    }
                }
            });
        }
        finally { lifecycle.Release(); }
    }

    int InferPointerWidthBytes() =>
        memory is NativeMemorySource nms ? nms.PointerSize : NativeStructureClusterer.DetectPointerSize(memory);

    bool TryParseBaseExpression(string expr, out ulong address, out string desc, out string error)
    {
        address = 0;
        desc = expr;
        error = "";

        int plusIdx = expr.IndexOf('+');
        if (plusIdx > 0)
        {
            string modPart = expr[..plusIdx].Trim().Trim('"');
            string offPart = expr[(plusIdx + 1)..].Trim();
            if (!TryParseHexOrDecUlong(offPart, out ulong rva))
            {
                error = $"偏移量无法解析：{offPart}";
                return false;
            }
            var mod = memory.Modules.FirstOrDefault(m =>
                m.Name.Equals(modPart, StringComparison.OrdinalIgnoreCase)
                || Path.GetFileNameWithoutExtension(m.Name).Equals(modPart, StringComparison.OrdinalIgnoreCase));
            if (mod is null)
            {
                error = $"未在目标进程中找到模块「{modPart}」。";
                return false;
            }
            if (mod.Length <= 0 || rva >= (ulong)mod.Length || rva > ulong.MaxValue - mod.Address)
            {
                error = $"模块偏移 0x{rva:X} 超出模块「{mod.Name}」范围（0x{Math.Max(0, mod.Length):X}）。";
                return false;
            }
            address = mod.Address + rva;
            desc = $"{mod.Name}+0x{rva:X}";
            return true;
        }

        if (!TryParseHexUlong(expr, out address) || address < 0x10000UL)
        {
            error = $"无效地址：{expr}（请输入十六进制地址或 模块名+偏移）。";
            return false;
        }
        desc = $"0x{address:X}";
        return true;
    }

    public static bool TryParsePointerOffsetList(string text, out List<long> offsets, out string error)
    {
        offsets = [];
        error = "";
        if (string.IsNullOrWhiteSpace(text)) return true;
        var tokens = text.Split([',', ';', ' ', '\t', '→'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string tok in tokens)
        {
            string s = tok;
            long sign = 1;
            if (s.StartsWith('-')) { sign = -1; s = s[1..]; }
            else if (s.StartsWith('+')) { s = s[1..]; }
            if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
            if (!long.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out long v) || v == long.MinValue)
            {
                error = $"无效指针偏移「{tok}」（请用十六进制，如 18, 40, -10）。";
                return false;
            }
            offsets.Add(checked(sign * v));
        }
        if (offsets.Count > 8)
        {
            error = "指针链层级最多支持 8 级。";
            return false;
        }
        return true;
    }

    static bool TryParseHexUlong(string text, out ulong value)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
    }

    static bool TryParseHexOrDecUlong(string text, out ulong value)
    {
        string s = text.Trim();
        if (s.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
            return ulong.TryParse(s[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value);
        return ulong.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out value)
            || ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    static void ParseCompareArgs(ScanCompareMode mode, string? arg1, string? arg2, out double p1, out double p2)
    {
        p1 = p2 = 0;
        switch (mode)
        {
            case ScanCompareMode.Increased:
            case ScanCompareMode.Decreased:
            case ScanCompareMode.Changed:
            case ScanCompareMode.Unchanged:
                return;
            case ScanCompareMode.Exact:
            case ScanCompareMode.IncreasedBy:
            case ScanCompareMode.DecreasedBy:
            case ScanCompareMode.GreaterThan:
            case ScanCompareMode.LessThan:
                if (string.IsNullOrWhiteSpace(arg1)
                    || !double.TryParse(arg1.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out p1)
                    || !double.IsFinite(p1))
                    throw new FormatException("请输入有效的数字参数。");
                if (mode is ScanCompareMode.IncreasedBy or ScanCompareMode.DecreasedBy)
                {
                    p1 = Math.Abs(p1);
                    if (p1 == 0)
                        throw new FormatException("增减差值须大于 0；查找未变数值请使用「未变 =」。");
                }
                return;
            case ScanCompareMode.Between:
                if (string.IsNullOrWhiteSpace(arg2) && !string.IsNullOrWhiteSpace(arg1) && TryParseRangeBounds(arg1.Trim(), out p1, out p2))
                    return;
                if (string.IsNullOrWhiteSpace(arg1) || string.IsNullOrWhiteSpace(arg2)
                    || !double.TryParse(arg1.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double a) || !double.IsFinite(a)
                    || !double.TryParse(arg2.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double b) || !double.IsFinite(b))
                    throw new FormatException("区间查找请填写如 100..200 或 100~200 的上下界。");
                p1 = Math.Min(a, b);
                p2 = Math.Max(a, b);
                return;
        }
    }

    static bool MatchesCompare(ReadOnlySpan<byte> prevSpan, ReadOnlySpan<byte> currSpan, NumberKind kind, ScanCompareMode mode, double arg1, double arg2)
    {
        if (mode == ScanCompareMode.Unchanged) return currSpan.SequenceEqual(prevSpan);
        if (mode == ScanCompareMode.Changed) return !currSpan.SequenceEqual(prevSpan);

        if (kind == NumberKind.Int64 && prevSpan.Length == 8 && currSpan.Length == 8)
        {
            long prevI64 = BitConverter.ToInt64(prevSpan);
            long currI64 = BitConverter.ToInt64(currSpan);
            if (mode == ScanCompareMode.Increased) return currI64 > prevI64;
            if (mode == ScanCompareMode.Decreased) return currI64 < prevI64;
            if (mode == ScanCompareMode.GreaterThan && arg1 is >= long.MinValue and <= long.MaxValue) return currI64 > (long)Math.Floor(arg1);
            if (mode == ScanCompareMode.LessThan && arg1 is >= long.MinValue and <= long.MaxValue) return currI64 < (long)Math.Ceiling(arg1);
            if (mode == ScanCompareMode.Exact && arg1 is >= long.MinValue and <= long.MaxValue && Math.Truncate(arg1) == arg1)
                return currI64 == (long)arg1;
            if (mode == ScanCompareMode.Between && arg1 is >= long.MinValue and <= long.MaxValue && arg2 is >= long.MinValue and <= long.MaxValue)
                return currI64 >= (long)Math.Ceiling(arg1) && currI64 <= (long)Math.Floor(arg2);
            if (mode == ScanCompareMode.IncreasedBy && arg1 is > 0 and <= long.MaxValue && Math.Truncate(arg1) == arg1)
                return currI64 > prevI64 && unchecked((ulong)(currI64 - prevI64)) == (ulong)(long)arg1;
            if (mode == ScanCompareMode.DecreasedBy && arg1 is > 0 and <= long.MaxValue && Math.Truncate(arg1) == arg1)
                return currI64 < prevI64 && unchecked((ulong)(prevI64 - currI64)) == (ulong)(long)arg1;
        }

        double prev = Numbers.Decode(prevSpan, kind);
        double curr = Numbers.Decode(currSpan, kind);
        if (!double.IsFinite(curr)) return false;
        double eps = kind == NumberKind.Float32 ? 1e-3 : kind == NumberKind.Float64 ? 1e-6 : 1e-9;

        return mode switch
        {
            ScanCompareMode.Exact => Math.Abs(curr - arg1) <= eps,
            ScanCompareMode.Between => curr >= arg1 - eps && curr <= arg2 + eps,
            ScanCompareMode.GreaterThan => curr > arg1,
            ScanCompareMode.LessThan => curr < arg1,
            ScanCompareMode.Increased => double.IsFinite(prev) && curr > prev,
            ScanCompareMode.Decreased => double.IsFinite(prev) && curr < prev,
            ScanCompareMode.IncreasedBy => double.IsFinite(prev) && Math.Abs((curr - prev) - arg1) <= eps,
            ScanCompareMode.DecreasedBy => double.IsFinite(prev) && Math.Abs((prev - curr) - arg1) <= eps,
            _ => false
        };
    }

    static ulong PackSampleBits(ReadOnlySpan<byte> sample) => sample.Length switch
    {
        1 => sample[0],
        2 => BitConverter.ToUInt16(sample),
        4 => BitConverter.ToUInt32(sample),
        _ => BitConverter.ToUInt64(sample)
    };

    static byte[] UnpackSampleBits(ulong bits, int size) => BitConverter.GetBytes(bits)[..size];

    void MaybePublishUnknownRefineProgress(ref long lastTick, long scanned, long totalBytes, long totalMatches, ScanCompareMode mode, TimeSpan started)
    {
        long nowTick = Environment.TickCount64;
        long prevTick = Volatile.Read(ref lastTick);
        if (nowTick - prevTick >= 120 && Interlocked.CompareExchange(ref lastTick, nowTick, prevTick) == prevTick)
        {
            lock (gate)
            {
                exactProgress = new(scanned, totalBytes, clock.Elapsed - started);
                exactMatchCount = (int)Math.Min(totalMatches, int.MaxValue);
                status = $"全进程未知缩窄中（{FormatCompareModeLabel(mode)}）· 已扫 {scanned / 1048576.0:F1} MiB · 命中 {totalMatches:N0}";
            }
        }
    }

    static int ReadRandomAccessExactlyOrLess(Microsoft.Win32.SafeHandles.SafeFileHandle handle, Span<byte> dest, long fileOffset)
    {
        int total = 0;
        while (total < dest.Length)
        {
            int n = RandomAccess.Read(handle, dest[total..], fileOffset + total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }

    static bool ReadRegionWithPageFallback(IMemorySource memory, ulong baseAddress, byte[] dest, int length, out bool[]? readablePages)
    {
        if (memory.Read(baseAddress, dest, length))
        {
            readablePages = null;
            return true;
        }
        int basePageOffset = (int)(baseAddress & 0xFFFUL);
        int pageCount = (basePageOffset + length + 4095) >> 12;
        if (pageCount <= 1)
        {
            readablePages = null;
            return false;
        }

        var pages = new bool[pageCount];
        byte[] pageBuf = new byte[4096];
        bool anyOk = false;
        int off = 0;
        for (int p = 0; p < pageCount && off < length; p++)
        {
            ulong pageAddr = baseAddress + (ulong)off;
            int toPageEnd = 4096 - (int)(pageAddr & 0xFFFUL);
            int pageLen = Math.Min(toPageEnd, length - off);
            if (memory.Read(pageAddr, pageBuf, pageLen))
            {
                Buffer.BlockCopy(pageBuf, 0, dest, off, pageLen);
                pages[p] = true;
                anyOk = true;
            }
            else
            {
                dest.AsSpan(off, pageLen).Clear();
            }
            off += pageLen;
        }
        readablePages = anyOk ? pages : null;
        return anyOk;
    }

    static bool IsSpanReadable(bool[] readablePages, ulong baseAddress, int byteOffset, int width)
    {
        int basePageOffset = (int)(baseAddress & 0xFFFUL);
        int firstPage = (basePageOffset + byteOffset) >> 12;
        int lastPage = (basePageOffset + byteOffset + width - 1) >> 12;
        if ((uint)firstPage >= (uint)readablePages.Length || (uint)lastPage >= (uint)readablePages.Length)
            return false;
        for (int p = firstPage; p <= lastPage; p++)
            if (!readablePages[p]) return false;
        return true;
    }

    static byte[] BuildReadableSlotMask(bool[] readablePages, ulong baseAddress, int slotCount, int alignment, int elemSize)
    {
        var mask = new byte[(slotCount + 7) >> 3];
        for (int slot = 0; slot < slotCount; slot++)
        {
            if (IsSpanReadable(readablePages, baseAddress, slot * alignment, elemSize))
                mask[slot >> 3] |= (byte)(1 << (slot & 7));
        }
        return mask;
    }

    static string FormatCompareModeLabel(ScanCompareMode mode) => mode switch
    {
        ScanCompareMode.Exact => "精确值",
        ScanCompareMode.Between => "区间值",
        ScanCompareMode.Increased => "数值变大 ↑",
        ScanCompareMode.Decreased => "数值变小 ↓",
        ScanCompareMode.Changed => "已变动 ≠",
        ScanCompareMode.Unchanged => "数值未变 =",
        ScanCompareMode.IncreasedBy => "增加了",
        ScanCompareMode.DecreasedBy => "减少了",
        ScanCompareMode.GreaterThan => "大于 >",
        ScanCompareMode.LessThan => "小于 <",
        _ => mode.ToString()
    };
}
