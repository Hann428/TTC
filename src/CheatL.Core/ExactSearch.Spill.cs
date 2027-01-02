using System.Buffers.Binary;

namespace CheatL.Core;

public sealed partial class Scanner
{
    internal readonly record struct SpilledHit(ulong Address, ulong SampleBits, NumberKind Kind);

    internal sealed class ExactHitSpillFile
    {
        public string FilePath { get; }
        public long Count { get; }
        int refCount = 1;

        public ExactHitSpillFile(string filePath, long count)
        {
            FilePath = filePath;
            Count = count;
        }

        public void AddRef() => Interlocked.Increment(ref refCount);

        public void Release()
        {
            if (Interlocked.Decrement(ref refCount) == 0)
            {
                try { if (File.Exists(FilePath)) File.Delete(FilePath); } catch { }
            }
        }

        public IEnumerable<SpilledHit[]> ReadBatches(int batchSize = 65536, CancellationToken token = default)
        {
            const int RecordBytes = 17;
            byte[] raw = new byte[batchSize * RecordBytes];
            using var fs = new FileStream(FilePath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.SequentialScan);
            long remaining = Count;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                int take = (int)Math.Min(remaining, batchSize);
                int needBytes = take * RecordBytes;
                int offset = 0;
                while (offset < needBytes)
                {
                    int read = fs.Read(raw, offset, needBytes - offset);
                    if (read <= 0) break;
                    offset += read;
                }
                int got = offset / RecordBytes;
                if (got <= 0) yield break;
                var batch = new SpilledHit[got];
                for (int i = 0; i < got; i++)
                {
                    int p = i * RecordBytes;
                    ulong addr = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(p, 8));
                    ulong bits = BinaryPrimitives.ReadUInt64LittleEndian(raw.AsSpan(p + 8, 8));
                    var kind = (NumberKind)raw[p + 16];
                    batch[i] = new SpilledHit(addr, bits, kind);
                }
                remaining -= got;
                yield return batch;
            }
        }
    }

    internal sealed class ExactHitSpillWriter : IDisposable
    {
        public const long MaxSpilledHits = 64_000_000;
        const int RecordBytes = 17;
        readonly string filePath;
        readonly FileStream stream;
        readonly byte[] writeBuf = new byte[65536 * RecordBytes];
        int bufferedRecords;
        bool sealedOk;
        bool disposed;

        public long Count { get; private set; }

        public ExactHitSpillWriter()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "CheatL-Scan");
            Directory.CreateDirectory(tempDir);
            filePath = Path.Combine(tempDir, $"exact_{Guid.NewGuid():N}.hits");
            stream = new FileStream(filePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, FileOptions.SequentialScan);
        }

        public bool Append(ulong address, NumberKind kind, ulong sampleBits)
        {
            if (Count >= MaxSpilledHits) return false;
            int p = bufferedRecords * RecordBytes;
            BinaryPrimitives.WriteUInt64LittleEndian(writeBuf.AsSpan(p, 8), address);
            BinaryPrimitives.WriteUInt64LittleEndian(writeBuf.AsSpan(p + 8, 8), sampleBits);
            writeBuf[p + 16] = (byte)kind;
            bufferedRecords++;
            Count++;
            if (bufferedRecords >= 65536)
                FlushBuffer();
            return true;
        }

        void FlushBuffer()
        {
            if (bufferedRecords == 0) return;
            stream.Write(writeBuf, 0, bufferedRecords * RecordBytes);
            bufferedRecords = 0;
        }

        public ExactHitSpillFile Seal()
        {
            FlushBuffer();
            stream.Flush(flushToDisk: false);
            stream.Dispose();
            sealedOk = true;
            disposed = true;
            return new ExactHitSpillFile(filePath, Count);
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            try { stream.Dispose(); } catch { }
            if (!sealedOk)
            {
                try { if (File.Exists(filePath)) File.Delete(filePath); } catch { }
            }
        }
    }

    ExactHitSpillFile? exactSpill;

    void ClearExactSpillLocked()
    {
        exactSpill?.Release();
        exactSpill = null;
    }

    void ClearUndoHistoryLocked()
    {
        foreach (var b in exactUndoHistory)
            b.SpillFile?.Release();
        exactUndoHistory.Clear();
    }

    void RunSpilledExactRefine(
        ExactHitSpillFile prevSpill,
        ExactQuery query,
        List<ExactHit> found,
        List<ulong>? actualBits,
        ref ExactHitSpillWriter? nextSpill,
        ref long scannedBytes,
        ref long? totalBytes,
        TimeSpan started,
        Action<bool> publishProgress,
        CancellationToken token)
    {
        const int CoalesceWindow = 65536;
        int previewCap = Math.Min(options.MaxCandidates, options.MaxTracked);
        byte[] blockBuf = new byte[CoalesceWindow + 16];
        byte[] singleBuf = new byte[8];
        long processedHits = 0;
        long lastProgressTick = Environment.TickCount64;
        totalBytes = prevSpill.Count * 4L;
        publishProgress(true);

        foreach (var batch in prevSpill.ReadBatches(65536, token))
        {
            token.ThrowIfCancellationRequested();
            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
            Array.Sort(batch, static (a, b) =>
            {
                int c = a.Address.CompareTo(b.Address);
                return c != 0 ? c : a.Kind.CompareTo(b.Kind);
            });

            int i = 0;
            while (i < batch.Length)
            {
                token.ThrowIfCancellationRequested();
                ulong winStart = batch[i].Address;
                ulong winEnd = winStart + (ulong)Numbers.Size(batch[i].Kind);
                int j = i + 1;
                while (j < batch.Length)
                {
                    ulong end = batch[j].Address + (ulong)Numbers.Size(batch[j].Kind);
                    if (end >= winStart && end - winStart <= CoalesceWindow)
                    {
                        if (end > winEnd) winEnd = end;
                        j++;
                    }
                    else break;
                }

                int winLen = (int)(winEnd - winStart);
                bool winOk = memory.Read(winStart, blockBuf, winLen);
                double readTime = clock.Elapsed.TotalSeconds;
                scannedBytes += winLen;
                Interlocked.Add(ref exactVisited, winLen);
                Interlocked.Add(ref readBytes, winLen);
                if (!winOk) Interlocked.Increment(ref failures);

                for (int k = i; k < j; k++)
                {
                    var h = batch[k];
                    if (!TryResolveRefinePattern(query, h.Kind, out var pattern, out var effectiveKind))
                        continue;
                    int elemSize = pattern.Length;
                    ReadOnlySpan<byte> sample;
                    if (winOk && h.Address >= winStart && (long)(h.Address - winStart) + elemSize <= winLen)
                    {
                        sample = blockBuf.AsSpan((int)(h.Address - winStart), elemSize);
                    }
                    else
                    {
                        if (!memory.Read(h.Address, singleBuf, elemSize)) continue;
                        sample = singleBuf.AsSpan(0, elemSize);
                    }
                    if (!pattern.Matches(sample, effectiveKind)) continue;
                    ulong bits = PackSampleBits(sample);
                    if (nextSpill != null)
                    {
                        if (!nextSpill.Append(h.Address, effectiveKind, bits))
                        {
                            lock (gate) { exactOverflow = true; status = "匹配超过 6,400 万项安全上限，已停止。"; }
                            return;
                        }
                        if (found.Count < previewCap)
                        {
                            found.Add(new(h.Address, h.Address, elemSize, effectiveKind, readTime));
                            actualBits?.Add(bits);
                        }
                    }
                    else if (found.Count < ExactLimit)
                    {
                        found.Add(new(h.Address, h.Address, elemSize, effectiveKind, readTime));
                        actualBits?.Add(bits);
                    }
                    else
                    {
                        nextSpill = new ExactHitSpillWriter();
                        for (int m = 0; m < found.Count; m++)
                        {
                            ulong mb = actualBits != null && m < actualBits.Count ? actualBits[m] : 0UL;
                            nextSpill.Append(found[m].Address, found[m].Kind, mb);
                        }
                        if (found.Count > previewCap)
                        {
                            found.RemoveRange(previewCap, found.Count - previewCap);
                            if (actualBits != null && actualBits.Count > previewCap)
                                actualBits.RemoveRange(previewCap, actualBits.Count - previewCap);
                        }
                        nextSpill.Append(h.Address, effectiveKind, bits);
                    }
                }

                processedHits += (j - i);
                i = j;
                long nowTick = Environment.TickCount64;
                if (nowTick - lastProgressTick >= 100)
                {
                    lastProgressTick = nowTick;
                    long totalMatches = nextSpill != null ? nextSpill.Count : found.Count;
                    lock (gate)
                    {
                        exactMatchCount = (int)Math.Min(totalMatches, int.MaxValue);
                        exactProgress = new(processedHits * 4L, prevSpill.Count * 4L, clock.Elapsed - started);
                        status = $"正在流式缩窄 {prevSpill.Count:N0} 项命中 · 已处理 {processedHits:N0} · 剩余 {totalMatches:N0}…";
                    }
                }
            }
        }
        publishProgress(true);
    }

    void RunSpilledCompareRefine(
        ExactHitSpillFile prevSpill,
        ScanCompareMode mode,
        double arg1,
        double arg2,
        List<ExactHit> found,
        List<ulong> actualBits,
        ref ExactHitSpillWriter? nextSpill,
        ref long scannedBytes,
        TimeSpan started,
        CancellationToken token)
    {
        const int CoalesceWindow = 65536;
        int previewCap = Math.Min(options.MaxCandidates, options.MaxTracked);
        byte[] blockBuf = new byte[CoalesceWindow + 16];
        byte[] singleBuf = new byte[8];
        long processedHits = 0;
        long lastProgressTick = Environment.TickCount64;

        foreach (var batch in prevSpill.ReadBatches(65536, token))
        {
            token.ThrowIfCancellationRequested();
            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
            Array.Sort(batch, static (a, b) =>
            {
                int c = a.Address.CompareTo(b.Address);
                return c != 0 ? c : a.Kind.CompareTo(b.Kind);
            });

            int i = 0;
            while (i < batch.Length)
            {
                token.ThrowIfCancellationRequested();
                ulong winStart = batch[i].Address;
                ulong winEnd = winStart + (ulong)Numbers.Size(batch[i].Kind);
                int j = i + 1;
                while (j < batch.Length)
                {
                    ulong end = batch[j].Address + (ulong)Numbers.Size(batch[j].Kind);
                    if (end >= winStart && end - winStart <= CoalesceWindow)
                    {
                        if (end > winEnd) winEnd = end;
                        j++;
                    }
                    else break;
                }

                int winLen = (int)(winEnd - winStart);
                bool winOk = memory.Read(winStart, blockBuf, winLen);
                double readTime = clock.Elapsed.TotalSeconds;
                scannedBytes += winLen;
                Interlocked.Add(ref exactVisited, winLen);
                Interlocked.Add(ref readBytes, winLen);
                if (!winOk) Interlocked.Increment(ref failures);

                for (int k = i; k < j; k++)
                {
                    var h = batch[k];
                    int elemSize = Numbers.Size(h.Kind);
                    ReadOnlySpan<byte> currSpan;
                    if (winOk && h.Address >= winStart && (long)(h.Address - winStart) + elemSize <= winLen)
                    {
                        currSpan = blockBuf.AsSpan((int)(h.Address - winStart), elemSize);
                    }
                    else
                    {
                        if (!memory.Read(h.Address, singleBuf, elemSize)) continue;
                        currSpan = singleBuf.AsSpan(0, elemSize);
                    }
                    ReadOnlySpan<byte> prevSpan = UnpackSampleBits(h.SampleBits, elemSize);
                    if (!MatchesCompare(prevSpan, currSpan, h.Kind, mode, arg1, arg2)) continue;
                    ulong bits = PackSampleBits(currSpan);

                    if (nextSpill != null)
                    {
                        if (!nextSpill.Append(h.Address, h.Kind, bits))
                        {
                            lock (gate) { exactOverflow = true; status = "匹配超过 6,400 万项安全上限，已停止。"; }
                            return;
                        }
                        if (found.Count < previewCap)
                        {
                            found.Add(new(h.Address, h.Address, elemSize, h.Kind, readTime));
                            actualBits.Add(bits);
                        }
                    }
                    else if (found.Count < ExactLimit)
                    {
                        found.Add(new(h.Address, h.Address, elemSize, h.Kind, readTime));
                        actualBits.Add(bits);
                    }
                    else
                    {
                        nextSpill = new ExactHitSpillWriter();
                        for (int m = 0; m < found.Count; m++)
                            nextSpill.Append(found[m].Address, found[m].Kind, actualBits[m]);
                        if (found.Count > previewCap)
                        {
                            found.RemoveRange(previewCap, found.Count - previewCap);
                            actualBits.RemoveRange(previewCap, actualBits.Count - previewCap);
                        }
                        nextSpill.Append(h.Address, h.Kind, bits);
                    }
                }

                processedHits += (j - i);
                i = j;
                long nowTick = Environment.TickCount64;
                if (nowTick - lastProgressTick >= 100)
                {
                    lastProgressTick = nowTick;
                    long totalMatches = nextSpill != null ? nextSpill.Count : found.Count;
                    lock (gate)
                    {
                        exactMatchCount = (int)Math.Min(totalMatches, int.MaxValue);
                        exactProgress = new(processedHits * 4L, prevSpill.Count * 4L, clock.Elapsed - started);
                        status = $"正在流式条件缩窄（{FormatCompareModeLabel(mode)}）· 剩余 {totalMatches:N0} 项…";
                    }
                }
            }
        }
    }
}
