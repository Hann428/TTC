using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace CheatL.Core;

public sealed partial class Scanner
{
    const int FastExactChunkSize = 2 * 1024 * 1024;
    const int FastSubBlockSize = 65536;

    /// <summary>
    /// Stops an in-progress exact scan without throwing or waiting for full memory coverage.
    /// Restores the prior exact baseline if this was a refinement pass.
    /// </summary>
    public async Task<bool> StopExactScanAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            bool wasSearching;
            lock (gate)
            {
                wasSearching = !disposed && exactSearching;
            }
            if (!wasSearching) return false;
            await StopScanWorkerOnlyAsync();
            return true;
        }
        finally { lifecycle.Release(); }
    }

    bool ShouldUseFastExactScan() => options.FastExactScan ?? (memory is NativeMemorySource);

    void RunFastFirstScan(
        ExactQuery query,
        int alignment,
        IReadOnlyList<MemoryRegion>? scope,
        List<ExactHit> found,
        List<ulong>? actualBits,
        ref ExactHitSpillWriter? spillWriter,
        ref bool incompleteCoverage,
        ref long scannedBytes,
        ref long? totalBytes,
        TimeSpan started,
        Action<bool> publishProgress,
        CancellationToken token)
    {
        List<MemoryRegion> regions;
        if (scope != null)
        {
            regions = new List<MemoryRegion>(scope.Count);
            foreach (var r in scope)
            {
                token.ThrowIfCancellationRequested();
                if (r.Length <= 0) throw new InvalidOperationException("无效扫描块。");
                regions.Add(r);
            }
        }
        else if (memory is NativeMemorySource native)
        {
            regions = native.FastExactRegions(FastExactChunkSize);
        }
        else
        {
            regions = CoalesceRegions(memory.Regions(), FastExactChunkSize, token);
        }

        long planned = 0;
        int maxLen = FastSubBlockSize;
        for (int i = 0; i < regions.Count; i++)
        {
            int len = regions[i].Length;
            if (len <= 0) throw new InvalidOperationException("无效扫描块。");
            planned += len;
            if (len > maxLen) maxLen = len;
        }
        totalBytes = planned;
        publishProgress(true);
        if (regions.Count == 0) return;

        var patterns = query.Patterns;
        bool has8BytePattern = patterns.ContainsKey(NumberKind.Int64) || patterns.ContainsKey(NumberKind.Float64);
        bool hasInt32Exact = patterns.TryGetValue(NumberKind.Int32, out var int32Pat) && !int32Pat.Interval.HasValue;
        uint int32ExactNeedle = hasInt32Exact ? BitConverter.ToUInt32(int32Pat.Bytes) : 0;

        int pageSize = Environment.SystemPageSize;
        int maxDegree = Math.Clamp(Environment.ProcessorCount, 2, 8);
        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scanToken = scanCts.Token;

        var hitLock = new object();
        var merged = new List<(ExactHit Hit, ulong Bits)>(1024);
        int previewCap = Math.Min(options.MaxCandidates, options.MaxTracked);
        ExactHitSpillWriter? localSpill = spillWriter;
        int overflowFlag = 0;
        int incompleteFlag = 0;
        long scannedAtomic = 0;
        long lastProgressTick = Environment.TickCount64;

        void MaybePublish(long addedBytes)
        {
            long totalScanned = Interlocked.Add(ref scannedAtomic, addedBytes);
            long tick = Environment.TickCount64;
            long prev = Volatile.Read(ref lastProgressTick);
            if (tick - prev < 80) return;
            if (Interlocked.CompareExchange(ref lastProgressTick, tick, prev) != prev) return;
            lock (gate)
            {
                exactProgress = new(totalScanned, planned, clock.Elapsed - started);
                int matches = Volatile.Read(ref exactMatchCount);
                if (!exactOverflow)
                    status = $"全速查找中 · 已检查 {totalScanned / 1048576.0:F1} MiB · 匹配 {matches:N0} · 可随时停止";
            }
        }

        bool CommitLocal(List<(ExactHit Hit, ulong Bits)> local)
        {
            if (local.Count == 0) return true;
            lock (hitLock)
            {
                if (overflowFlag != 0) return false;
                if (localSpill == null && merged.Count + local.Count <= ExactLimit)
                {
                    merged.AddRange(local);
                    Volatile.Write(ref exactMatchCount, merged.Count);
                    return true;
                }
                if (localSpill == null)
                {
                    localSpill = new ExactHitSpillWriter();
                    for (int i = 0; i < merged.Count; i++)
                        localSpill.Append(merged[i].Hit.Address, merged[i].Hit.Kind, merged[i].Bits);
                    if (merged.Count > previewCap)
                        merged.RemoveRange(previewCap, merged.Count - previewCap);
                }
                for (int i = 0; i < local.Count; i++)
                {
                    if (!localSpill.Append(local[i].Hit.Address, local[i].Hit.Kind, local[i].Bits))
                    {
                        Volatile.Write(ref overflowFlag, 1);
                        Volatile.Write(ref exactMatchCount, (int)Math.Min(localSpill.Count, int.MaxValue));
                        lock (gate)
                        {
                            exactOverflow = true;
                            status = "匹配超过 6,400 万项安全上限，已停止；请换一个较少见的数值";
                        }
                        scanCts.Cancel();
                        return false;
                    }
                    if (merged.Count < previewCap)
                        merged.Add(local[i]);
                }
                Volatile.Write(ref exactMatchCount, (int)Math.Min(localSpill.Count, int.MaxValue));
                return true;
            }
        }

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegree,
            CancellationToken = scanToken
        };

        try
        {
            Parallel.ForEach(
                Partitioner.Create(0, regions.Count),
                parallelOptions,
                () => (Buffer: new byte[maxLen], Seam: new byte[8], Local: new List<(ExactHit Hit, ulong Bits)>(64)),
                (range, loopState, state) =>
                {
                    var buf = state.Buffer;
                    var seam = state.Seam;
                    var local = state.Local;

                    for (int idx = range.Item1; idx < range.Item2; idx++)
                    {
                        if (scanToken.IsCancellationRequested || loopState.ShouldExitCurrentIteration)
                            break;
                        if (!memory.IsAlive)
                            throw new InvalidOperationException("游戏进程已退出。");

                        var region = regions[idx];
                        local.Clear();

                        bool readable = memory.Read(region.Address, buf, region.Length);
                        double now = clock.Elapsed.TotalSeconds;
                        Interlocked.Add(ref exactVisited, region.Length);
                        Interlocked.Add(ref readBytes, region.Length);

                        if (readable)
                        {
                            ScanFastSpan(
                                buf.AsSpan(0, region.Length),
                                region.Address,
                                alignment,
                                query,
                                hasInt32Exact,
                                int32ExactNeedle,
                                now,
                                local,
                                int.MaxValue,
                                scanToken);

                            // Check 8-byte seam with immediate preceding contiguous region when applicable.
                            if (has8BytePattern && alignment == DefaultExactAlignment && idx > 0)
                            {
                                var prev = regions[idx - 1];
                                if (prev.Length >= 4 && region.Length >= 4
                                    && prev.Length % alignment == 0
                                    && prev.Address + (ulong)prev.Length == region.Address)
                                {
                                    ulong seamAddr = region.Address - 4;
                                    if (memory.Read(seamAddr, seam, 8))
                                    {
                                        Interlocked.Add(ref exactVisited, 8);
                                        Interlocked.Add(ref readBytes, 8);
                                        foreach (var (kind, pat) in patterns)
                                        {
                                            if (pat.Length == 8 && pat.Matches(seam.AsSpan(0, 8), kind))
                                            {
                                                local.Add((new ExactHit(seamAddr, seamAddr, 8, kind, now), BitConverter.ToUInt64(seam, 0)));
                                            }
                                        }
                                    }
                                }
                            }
                        }
                        else
                        {
                            Interlocked.Increment(ref failures);
                            if (!memory.IsAlive)
                                throw new InvalidOperationException("游戏进程已退出。");

                            if (region.Length <= pageSize)
                            {
                                Volatile.Write(ref incompleteFlag, 1);
                            }
                            else
                            {
                                // Page-level retry for partially unreadable chunks.
                                bool prevPageOk = false;
                                int prevPageLen = 0;
                                ulong prevPageEnd = 0;
                                for (int off = 0; off < region.Length;)
                                {
                                    if (scanToken.IsCancellationRequested || local.Count > ExactLimit) break;
                                    ulong pAddr = checked(region.Address + (ulong)off);
                                    int pLen = Math.Min(region.Length - off, pageSize - (int)(pAddr % (ulong)pageSize));
                                    if (memory.Read(pAddr, buf, pLen))
                                    {
                                        Interlocked.Add(ref exactVisited, pLen);
                                        Interlocked.Add(ref readBytes, pLen);
                                        int firstOff = (alignment - off % alignment) % alignment;
                                        double pageNow = clock.Elapsed.TotalSeconds;
                                        if (firstOff < pLen)
                                        {
                                            ScanFastSpan(
                                                buf.AsSpan(firstOff, pLen - firstOff),
                                                pAddr + (ulong)firstOff,
                                                alignment,
                                                query,
                                                hasInt32Exact,
                                                int32ExactNeedle,
                                                pageNow,
                                                local,
                                                ExactLimit + 1,
                                                scanToken);
                                        }
                                        // Check 8-byte seam across adjacent readable pages inside the fallback chunk.
                                        if (local.Count <= ExactLimit && has8BytePattern && alignment == DefaultExactAlignment
                                            && prevPageOk && prevPageLen >= 4 && pLen >= 4
                                            && prevPageEnd == pAddr && off % alignment == 0)
                                        {
                                            ulong seamAddr = pAddr - 4;
                                            if (memory.Read(seamAddr, seam, 8))
                                            {
                                                Interlocked.Add(ref exactVisited, 8);
                                                Interlocked.Add(ref readBytes, 8);
                                                foreach (var (kind, pat) in patterns)
                                                {
                                                    if (pat.Length == 8 && pat.Matches(seam.AsSpan(0, 8), kind))
                                                    {
                                                        local.Add((new ExactHit(seamAddr, seamAddr, 8, kind, pageNow), BitConverter.ToUInt64(seam, 0)));
                                                    }
                                                }
                                            }
                                        }
                                        prevPageOk = true;
                                        prevPageLen = pLen;
                                        prevPageEnd = pAddr + (ulong)pLen;
                                    }
                                    else
                                    {
                                        prevPageOk = false;
                                        Interlocked.Increment(ref failures);
                                        Volatile.Write(ref incompleteFlag, 1);
                                        if (!memory.IsAlive)
                                            throw new InvalidOperationException("游戏进程已退出。");
                                    }
                                    off += pLen;
                                }
                            }
                        }

                        if (local.Count > 0 && !CommitLocal(local))
                        {
                            loopState.Stop();
                            break;
                        }
                        MaybePublish(region.Length);
                    }
                    return state;
                },
                static _ => { });
        }
        catch (OperationCanceledException) when (overflowFlag != 0 && !token.IsCancellationRequested)
        {
            // Stopped cleanly because match cap (262,144) was reached.
        }
        catch (AggregateException agg)
        {
            if (token.IsCancellationRequested)
                token.ThrowIfCancellationRequested();
            if (overflowFlag != 0 && agg.InnerExceptions.All(e => e is OperationCanceledException))
            {
                // Stopped cleanly due to match cap.
            }
            else
            {
                throw agg.Flatten().InnerException ?? agg;
            }
        }

        spillWriter = localSpill;
        scannedBytes = Volatile.Read(ref scannedAtomic);
        if (incompleteFlag != 0) incompleteCoverage = true;
        if (overflowFlag != 0)
        {
            publishProgress(true);
            return;
        }

        token.ThrowIfCancellationRequested();
        merged.Sort(static (a, b) =>
        {
            int cmp = a.Hit.Address.CompareTo(b.Hit.Address);
            return cmp != 0 ? cmp : a.Hit.Kind.CompareTo(b.Hit.Kind);
        });
        found.EnsureCapacity(merged.Count);
        actualBits?.EnsureCapacity(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            found.Add(merged[i].Hit);
            actualBits?.Add(merged[i].Bits);
        }
        publishProgress(true);
    }

    void RunFastRefineScan(
        ExactQuery query,
        List<ExactHit> previous,
        List<ExactHit> found,
        List<ulong>? actualBits,
        ref long scannedBytes,
        ref long? totalBytes,
        TimeSpan started,
        Action<bool> publishProgress,
        CancellationToken token)
    {
        var patterns = query.Patterns;
        var groups = Enumerable.Range(0, previous.Count)
            .GroupBy(index =>
            {
                token.ThrowIfCancellationRequested();
                return (previous[index].Block, previous[index].Length);
            })
            .Select(g => (g.Key.Block, g.Key.Length, Indices: g.ToArray()))
            .ToArray();

        long planned = 0;
        int maxLen = FastSubBlockSize;
        for (int i = 0; i < groups.Length; i++)
        {
            planned += groups[i].Length;
            if (groups[i].Length > maxLen) maxLen = groups[i].Length;
        }
        totalBytes = planned;
        publishProgress(true);
        if (groups.Length == 0) return;

        int maxDegree = Math.Clamp(Environment.ProcessorCount, 2, 8);
        using var scanCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        var scanToken = scanCts.Token;

        var hitLock = new object();
        var merged = new List<(ExactHit Hit, ulong Bits)>(Math.Min(previous.Count, 1024));
        int overflowFlag = 0;
        long scannedAtomic = 0;
        long lastProgressTick = Environment.TickCount64;

        var parallelOptions = new ParallelOptions
        {
            MaxDegreeOfParallelism = maxDegree,
            CancellationToken = scanToken
        };

        try
        {
            Parallel.ForEach(
                Partitioner.Create(0, groups.Length),
                parallelOptions,
                () => (Buffer: new byte[maxLen], Single: new byte[8], Local: new List<(ExactHit Hit, ulong Bits)>(32)),
                (range, loopState, state) =>
                {
                    var buf = state.Buffer;
                    var single = state.Single;
                    var local = state.Local;

                    for (int gIdx = range.Item1; gIdx < range.Item2; gIdx++)
                    {
                        if (scanToken.IsCancellationRequested || loopState.ShouldExitCurrentIteration) break;
                        if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");

                        var group = groups[gIdx];
                        local.Clear();
                        bool blockReadable = memory.Read(group.Block, buf, group.Length);
                        double blockTime = clock.Elapsed.TotalSeconds;
                        Interlocked.Add(ref exactVisited, group.Length);
                        Interlocked.Add(ref readBytes, group.Length);
                        if (!blockReadable)
                        {
                            Interlocked.Increment(ref failures);
                            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                        }

                        foreach (int index in group.Indices)
                        {
                            var hit = previous[index];
                            if (!TryResolveRefinePattern(query, hit.Kind, out ExactPattern pattern, out NumberKind effectiveKind))
                                continue;

                            if (blockReadable)
                            {
                                int rel = (int)(hit.Address - hit.Block);
                                if ((uint)rel + (uint)pattern.Length <= (uint)group.Length)
                                {
                                    var sample = buf.AsSpan(rel, pattern.Length);
                                    if (pattern.Matches(sample, effectiveKind))
                                        local.Add((hit with { Kind = effectiveKind, Time = blockTime, PreviousIndex = index }, ReadSampleBits(sample)));
                                }
                                continue;
                            }

                            if (group.Length == pattern.Length) continue;
                            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                            bool readable = memory.Read(hit.Address, single, pattern.Length);
                            double readTime = clock.Elapsed.TotalSeconds;
                            Interlocked.Add(ref exactVisited, pattern.Length);
                            Interlocked.Add(ref readBytes, pattern.Length);
                            if (!readable)
                            {
                                Interlocked.Increment(ref failures);
                                if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
                                continue;
                            }
                            var s = single.AsSpan(0, pattern.Length);
                            if (pattern.Matches(s, effectiveKind))
                                local.Add((new ExactHit(hit.Address, hit.Address, pattern.Length, effectiveKind, readTime, index), ReadSampleBits(s)));
                        }

                        if (local.Count > 0)
                        {
                            lock (hitLock)
                            {
                                if (overflowFlag != 0) { loopState.Stop(); break; }
                                if (merged.Count + local.Count > ExactLimit)
                                {
                                    int room = Math.Max(0, ExactLimit - merged.Count);
                                    for (int i = 0; i < room; i++) merged.Add(local[i]);
                                    Volatile.Write(ref overflowFlag, 1);
                                    Volatile.Write(ref exactMatchCount, merged.Count);
                                    lock (gate)
                                    {
                                        exactOverflow = true;
                                        status = "匹配超过262144项，已停止；请换一个较少见的当前值再全范围查找";
                                    }
                                    scanCts.Cancel();
                                    loopState.Stop();
                                    break;
                                }
                                merged.AddRange(local);
                                Volatile.Write(ref exactMatchCount, merged.Count);
                            }
                        }

                        long totalScanned = Interlocked.Add(ref scannedAtomic, group.Length);
                        long tick = Environment.TickCount64;
                        long prevTick = Volatile.Read(ref lastProgressTick);
                        if (tick - prevTick >= 80 && Interlocked.CompareExchange(ref lastProgressTick, tick, prevTick) == prevTick)
                        {
                            lock (gate)
                            {
                                exactProgress = new(totalScanned, planned, clock.Elapsed - started);
                                int matches = Volatile.Read(ref exactMatchCount);
                                if (!exactOverflow)
                                    status = $"缩小结果中 · 已检查 {totalScanned / 1048576.0:F1} MiB · 匹配 {matches} · 可随时停止";
                            }
                        }
                    }
                    return state;
                },
                static _ => { });
        }
        catch (OperationCanceledException) when (overflowFlag != 0 && !token.IsCancellationRequested) { }
        catch (AggregateException agg)
        {
            if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
            if (overflowFlag == 0 || !agg.InnerExceptions.All(e => e is OperationCanceledException))
                throw agg.Flatten().InnerException ?? agg;
        }

        scannedBytes = Volatile.Read(ref scannedAtomic);
        if (overflowFlag != 0)
        {
            publishProgress(true);
            return;
        }

        token.ThrowIfCancellationRequested();
        merged.Sort(static (a, b) =>
        {
            int cmp = a.Hit.Address.CompareTo(b.Hit.Address);
            return cmp != 0 ? cmp : a.Hit.Kind.CompareTo(b.Hit.Kind);
        });
        found.EnsureCapacity(merged.Count);
        actualBits?.EnsureCapacity(merged.Count);
        for (int i = 0; i < merged.Count; i++)
        {
            found.Add(merged[i].Hit);
            actualBits?.Add(merged[i].Bits);
        }
        publishProgress(true);
    }

    static List<MemoryRegion> CoalesceRegions(IEnumerable<MemoryRegion> source, int maxChunkBytes, CancellationToken token)
    {
        var result = new List<MemoryRegion>();
        ulong runStart = 0;
        long runLen = 0;

        void Flush()
        {
            while (runLen > 0)
            {
                int take = (int)Math.Min(maxChunkBytes, runLen);
                result.Add(new MemoryRegion(runStart, take));
                runStart += (ulong)take;
                runLen -= take;
            }
        }

        foreach (var r in source)
        {
            token.ThrowIfCancellationRequested();
            if (r.Length <= 0) throw new InvalidOperationException("无效扫描块。");
            if (runLen > 0 && runStart + (ulong)runLen == r.Address && runLen + r.Length <= maxChunkBytes)
            {
                runLen += r.Length;
            }
            else
            {
                Flush();
                runStart = r.Address;
                runLen = r.Length;
            }
        }
        Flush();
        return result;
    }

    static ExactHit MakeFastHit(ulong regionBase, int regionLength, int offset, NumberKind kind, double time)
    {
        // Bind each hit to a compact 64 KiB sub-block so subsequent Refine reads only the tiny neighborhood!
        int subStart = offset & ~(FastSubBlockSize - 1);
        int subLen = Math.Min(FastSubBlockSize, regionLength - subStart);
        int width = Numbers.Size(kind);
        if (offset - subStart + width > subLen)
        {
            return new ExactHit(regionBase + (ulong)offset, regionBase + (ulong)offset, width, kind, time);
        }
        return new ExactHit(regionBase + (ulong)offset, regionBase + (ulong)subStart, subLen, kind, time);
    }

    static ulong ReadSampleBits(ReadOnlySpan<byte> sample) => sample.Length switch
    {
        sizeof(byte) => sample[0],
        sizeof(short) => BitConverter.ToUInt16(sample),
        sizeof(int) => BitConverter.ToUInt32(sample),
        _ => BitConverter.ToUInt64(sample)
    };

    static void ScanFastSpan(
        ReadOnlySpan<byte> span,
        ulong baseAddress,
        int alignment,
        ExactQuery query,
        bool hasInt32Exact,
        uint int32ExactNeedle,
        double now,
        List<(ExactHit Hit, ulong Bits)> local,
        int maxLocal,
        CancellationToken token)
    {
        int len = span.Length;
        foreach (var (kind, pattern) in query.Patterns)
        {
            token.ThrowIfCancellationRequested();
            if (local.Count >= maxLocal) return;
            if (pattern.Length > len) continue;

            if (!pattern.Interval.HasValue)
            {
                switch (pattern.Length)
                {
                    case 1:
                    {
                        byte needle = pattern.Bytes[0];
                        int pos = 0;
                        while (pos < len)
                        {
                            int rel = span[pos..].IndexOf(needle);
                            if (rel < 0) break;
                            int idx = pos + rel;
                            if (alignment == 1 || (idx % alignment) == 0)
                            {
                                local.Add((MakeFastHit(baseAddress, len, idx, kind, now), needle));
                                if (local.Count >= maxLocal) return;
                            }
                            pos = idx + 1;
                        }
                        break;
                    }
                    case 2 when alignment == 2:
                    {
                        ushort needle = BitConverter.ToUInt16(pattern.Bytes);
                        var words = MemoryMarshal.Cast<byte, ushort>(span[..(len & ~1)]);
                        int pos = 0;
                        while (pos < words.Length)
                        {
                            int rel = words[pos..].IndexOf(needle);
                            if (rel < 0) break;
                            int wIdx = pos + rel;
                            local.Add((MakeFastHit(baseAddress, len, wIdx * 2, kind, now), needle));
                            if (local.Count >= maxLocal) return;
                            pos = wIdx + 1;
                        }
                        break;
                    }
                    case 4 when alignment == 4:
                    {
                        uint needle = BitConverter.ToUInt32(pattern.Bytes);
                        var dwords = MemoryMarshal.Cast<byte, uint>(span[..(len & ~3)]);
                        int pos = 0;
                        while (pos < dwords.Length)
                        {
                            int rel = dwords[pos..].IndexOf(needle);
                            if (rel < 0) break;
                            int dIdx = pos + rel;
                            local.Add((MakeFastHit(baseAddress, len, dIdx * 4, kind, now), needle));
                            if (local.Count >= maxLocal) return;
                            pos = dIdx + 1;
                        }
                        break;
                    }
                    case 8 when alignment == 4:
                    {
                        ulong needle = BitConverter.ToUInt64(pattern.Bytes);
                        // Even 8-byte aligned offsets (0, 8, 16, ...) — hardware SIMD vectorized.
                        var qwordsEven = MemoryMarshal.Cast<byte, ulong>(span[..(len & ~7)]);
                        int pos = 0;
                        while (pos < qwordsEven.Length)
                        {
                            int rel = qwordsEven[pos..].IndexOf(needle);
                            if (rel < 0) break;
                            int qIdx = pos + rel;
                            local.Add((MakeFastHit(baseAddress, len, qIdx * 8, kind, now), needle));
                            if (local.Count >= maxLocal) return;
                            pos = qIdx + 1;
                        }
                        // Odd 4-byte aligned offsets (4, 12, 20, ...) — hardware SIMD vectorized.
                        if (len >= 12)
                        {
                            int oddSpanLen = (len - 4) & ~7;
                            var qwordsOdd = MemoryMarshal.Cast<byte, ulong>(span.Slice(4, oddSpanLen));
                            pos = 0;
                            while (pos < qwordsOdd.Length)
                            {
                                int rel = qwordsOdd[pos..].IndexOf(needle);
                                if (rel < 0) break;
                                int qIdx = pos + rel;
                                local.Add((MakeFastHit(baseAddress, len, 4 + qIdx * 8, kind, now), needle));
                                if (local.Count >= maxLocal) return;
                                pos = qIdx + 1;
                            }
                        }
                        break;
                    }
                    default:
                    {
                        for (int i = 0; i <= len - pattern.Length; i += alignment)
                        {
                            if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                            var sample = span.Slice(i, pattern.Length);
                            if (pattern.Matches(sample, kind))
                            {
                                local.Add((MakeFastHit(baseAddress, len, i, kind, now), ReadSampleBits(sample)));
                                if (local.Count >= maxLocal) return;
                            }
                        }
                        break;
                    }
                }
            }
            else
            {
                // Interval scan (roundUp, % capacity, or explicit low..high range mode)
                var (lower, upper) = pattern.Interval.Value;
                bool inclusiveLower = pattern.InclusiveLower;
                bool nonneg = pattern.Nonnegative;
                if (kind == NumberKind.Int32 && alignment == 4)
                {
                    double effLow = nonneg && lower < 0 ? 0.0 : lower;
                    bool effIncLow = nonneg && lower < 0 ? true : inclusiveLower;
                    if (upper >= int.MinValue && effLow <= int.MaxValue && !(effLow == int.MaxValue && !effIncLow))
                    {
                        double minD = effIncLow ? Math.Ceiling(effLow) : Math.Floor(effLow) + 1.0;
                        double maxD = Math.Floor(upper);
                        if (minD <= int.MaxValue && maxD >= int.MinValue && minD <= maxD)
                        {
                            int minI = minD <= int.MinValue ? int.MinValue : (int)minD;
                            int maxI = maxD >= int.MaxValue ? int.MaxValue : (int)maxD;
                            uint spanWidth = unchecked((uint)((long)maxI - minI));
                            var ints = MemoryMarshal.Cast<byte, int>(span[..(len & ~3)]);
                            for (int i = 0; i < ints.Length; i++)
                            {
                                int v = ints[i];
                                if (unchecked((uint)(v - minI)) <= spanWidth)
                                {
                                    local.Add((MakeFastHit(baseAddress, len, i * 4, kind, now), unchecked((uint)v)));
                                    if (local.Count >= maxLocal) return;
                                }
                            }
                        }
                    }
                }
                else if (kind == NumberKind.Float32 && alignment == 4)
                {
                    var floats = MemoryMarshal.Cast<byte, float>(span[..(len & ~3)]);
                    for (int i = 0; i < floats.Length; i++)
                    {
                        float v = floats[i];
                        if ((inclusiveLower ? v >= lower : v > lower) && v <= upper && (!nonneg || v >= 0f))
                        {
                            local.Add((MakeFastHit(baseAddress, len, i * 4, kind, now), BitConverter.SingleToUInt32Bits(v)));
                            if (local.Count >= maxLocal) return;
                        }
                    }
                }
                else if (kind == NumberKind.Float64 && alignment == 4)
                {
                    for (int i = 0; i <= len - 8; i += 4)
                    {
                        double v = MemoryMarshal.Read<double>(span.Slice(i, 8));
                        if ((inclusiveLower ? v >= lower : v > lower) && v <= upper && (!nonneg || v >= 0d))
                        {
                            local.Add((MakeFastHit(baseAddress, len, i, kind, now), BitConverter.DoubleToUInt64Bits(v)));
                            if (local.Count >= maxLocal) return;
                        }
                    }
                }
                else
                {
                    for (int i = 0; i <= len - pattern.Length; i += alignment)
                    {
                        if ((i & 8191) == 0) token.ThrowIfCancellationRequested();
                        var sample = span.Slice(i, pattern.Length);
                        if (pattern.Matches(sample, kind))
                        {
                            local.Add((MakeFastHit(baseAddress, len, i, kind, now), ReadSampleBits(sample)));
                            if (local.Count >= maxLocal) return;
                        }
                    }
                }
            }
        }

        // Packed 2-byte Int16/UInt16 SIMD pass (skipping offsets already covered by exact Int32)
        if (local.Count < maxLocal && query.Packed16 is { } p16 && len >= 2)
        {
            ushort needle16 = BitConverter.ToUInt16(p16.Pattern.Bytes);
            var words = MemoryMarshal.Cast<byte, ushort>(span[..(len & ~1)]);
            int pos = 0;
            while (pos < words.Length)
            {
                int rel = words[pos..].IndexOf(needle16);
                if (rel < 0) break;
                int wIdx = pos + rel;
                int byteOff = wIdx * 2;
                if (!(hasInt32Exact && (byteOff & 3) == 0 && byteOff + 4 <= len
                    && MemoryMarshal.Read<uint>(span.Slice(byteOff, 4)) == int32ExactNeedle))
                {
                    local.Add((MakeFastHit(baseAddress, len, byteOff, p16.Kind, now), needle16));
                    if (local.Count >= maxLocal) return;
                }
                pos = wIdx + 1;
            }
        }
    }
}
