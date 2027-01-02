using System.Diagnostics;
using System.Globalization;

namespace CheatL.Core;

public sealed partial class Scanner : IAsyncDisposable
{
    readonly IMemorySource memory;
    readonly ScanOptions options;
    readonly object gate = new();
    readonly SemaphoreSlim lifecycle = new(1, 1);
    readonly Dictionary<string, Candidate> candidates = new();
    readonly Dictionary<string, (ulong FrozenAddress, byte[] Bytes)> bisectFrozenBytes = new(StringComparer.Ordinal);
    readonly Dictionary<string, double> suppressed = new();
    readonly PriorityQueue<Candidate, (int Tier, double RefreshOrder, int Evidence, int Pairs, int Score, int Order)> trackingQueue = new();
    readonly Stopwatch clock = Stopwatch.StartNew();
    CancellationTokenSource? cancellation;
    CancellationTokenSource? lockCancellation;
    Task? worker;
    Task? lockWorker;
    bool disposed;
    bool running, discoveryOpen, firstWindowReady;
    long snapshotBytes, readBytes, failures;
    long confirmedBindingSequence;
    long windowOffset;
    string status = "已连接 · 尚未开始观察";
    double lastTrack;
    double nextReadDue;
    double trackingStarted;
    double lastPrune;
    sealed record Block(ulong Address, byte[] Bytes, bool Seam) { public double Time { get; set; } }
    public Scanner(IMemorySource memory, ScanOptions? options = null) { this.memory = memory; this.options = options ?? new(); this.options.Validate(); }
    public IMemorySource Memory => memory;
    public ScanStats Stats
    {
        get
        {
            lock (gate)
                return new(status, snapshotBytes, readBytes, failures, candidates.Count, candidates.Values.Count(x => x.LockedBytes != null), windowOffset)
                { Searching = running && (discoveryOpen || exactSearching) };
        }
    }

    public async Task StartAsync(long offset = 0, IReadOnlyList<MemoryRegion>? scope = null)
    {
        await lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await StopScanWorkerOnlyAsync();
            if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
            lock (gate)
            {
                ClearUnknownSnapshotLocked();
                exactUndoHistory.Clear();
                trackingStarted=nextReadDue=clock.Elapsed.TotalSeconds;exactHits=null; exactActualBits=null; exactDisplayedIds=null; exactComplete=false; exactVisited=0; exactProgress=null; exactOverflow=false; exactTruncated=false; exactQueryKind=ExactQueryKind.None; exactMatchCount=0; ClearUnconfirmedCandidates(); suppressed.Clear(); snapshotBytes = readBytes = failures = 0; windowOffset = offset; running = discoveryOpen = true; status = "正在建立轮换观察基线…"; }
            StartWorker(token => RunAsync(scope, token));
        }
        finally { lifecycle.Release(); }
    }

    // Lifecycle operations hold the mutex until the previous worker has joined
    // and the new worker, if any, owns its own token.
    void StartWorker(Func<CancellationToken, Task> run)
    {
        cancellation = new();
        var token = cancellation.Token;
        worker = Task.Run(() => run(token));
        lock (gate) EnsureLockWorkerRunningLocked();
    }

    void EnsureLockWorkerRunningLocked()
    {
        if (disposed || !memory.IsAlive) return;
        if (lockWorker != null && !lockWorker.IsCompleted && lockCancellation != null && !lockCancellation.IsCancellationRequested)
            return;
        lockCancellation?.Dispose();
        lockCancellation = new();
        var lockToken = lockCancellation.Token;
        lockWorker = Task.Run(() => RunLockPulseAsync(lockToken));
    }

    public async Task StopAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            if (!disposed) await StopWorkerAsync();
        }
        finally { lifecycle.Release(); }
    }

    /// <summary>
    /// Starts lightweight confirmed-field observation + high-frequency lock keeping without running a full-RAM sweep.
    /// Used when fields were already located via grouped struct scan, blueprints, or save cross-reference.
    /// </summary>
    public async Task StartConfirmedTrackingAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (running && firstWindowReady) return;
            await StopScanWorkerOnlyAsync();
            lock (gate)
            {
                trackingStarted = nextReadDue = clock.Elapsed.TotalSeconds;
                running = true;
                firstWindowReady = true;
                discoveryOpen = false;
                status = "已定位并持续观察中（可直接应用与锁定）";
            }
            StartWorker(RunConfirmedOnlyAsync);
        }
        finally { lifecycle.Release(); }
    }

    async Task RunConfirmedOnlyAsync(CancellationToken token)
    {
        try
        {
            while (!token.IsCancellationRequested && memory.IsAlive)
            {
                var targets = new List<(string Id, ulong Address, NumberKind Kind, DynamicAddressResolver? Resolver)>();
                lock (gate)
                {
                    foreach (var c in candidates.Values)
                    {
                        if (c.Confirmed)
                            targets.Add((c.Id, c.Address, c.Kind, c.DynamicResolver));
                    }
                }
                double now = clock.Elapsed.TotalSeconds;
                foreach (var t in targets)
                {
                    if (token.IsCancellationRequested) break;
                    ulong liveAddr = t.Address;
                    bool resolved = true;
                    if (t.Resolver != null)
                        resolved = t.Resolver.TryResolve(memory, out liveAddr);
                    var buf = new byte[Numbers.Size(t.Kind)];
                    bool ok = resolved && memory.Read(liveAddr, buf, buf.Length);
                    lock (gate)
                    {
                        if (!candidates.TryGetValue(t.Id, out var c)) continue;
                        if (ok)
                        {
                            c.DynamicUnavailable = false;
                            Observe(c, buf, now);
                            Interlocked.Add(ref readBytes, buf.Length);
                        }
                        else if (!resolved)
                        {
                            c.DynamicUnavailable = true;
                        }
                    }
                }
                await Task.Delay(150, token);
            }
        }
        catch (OperationCanceledException) { }
    }

    async Task StopScanWorkerOnlyAsync()
    {
        cancellation?.Cancel();
        Exception? firstFailure = null;
        try
        {
            if (worker != null)
            {
                try { await worker; }
                catch (OperationCanceledException) { }
                catch (Exception ex) { firstFailure = ex; }
            }
        }
        finally
        {
            cancellation?.Dispose();
            cancellation = null;
            worker = null;
            lock (gate)
            {
                running = firstWindowReady = false;
                exactSearching = false;
                bisectFrozenBytes.Clear();
                if (!memory.IsAlive || disposed)
                {
                    foreach (var candidate in candidates.Values)
                        candidate.LockedBytes = null;
                }
            }
        }
        if (firstFailure != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    async Task StopWorkerAsync()
    {
        cancellation?.Cancel();
        lockCancellation?.Cancel();
        Exception? firstFailure = null;
        try
        {
            if (worker != null)
            {
                try { await worker; }
                catch (OperationCanceledException) { }
                catch (Exception ex) { firstFailure = ex; }
            }
            if (lockWorker != null)
            {
                try { await lockWorker; }
                catch (OperationCanceledException) { }
                catch (Exception ex) { firstFailure ??= ex; }
            }
        }
        finally
        {
            cancellation?.Dispose();
            cancellation = null;
            lockCancellation?.Dispose();
            lockCancellation = null;
            worker = null;
            lockWorker = null;
            lock (gate)
            {
                running = firstWindowReady = false;
                exactSearching = false;
                bisectFrozenBytes.Clear();
                // An address can be reused while no scanner is observing it.
                foreach (var candidate in candidates.Values)
                {
                    candidate.LockedBytes = null;
                    if (!candidate.AdaptivePromoted)
                    {
                        if (candidate.TrialWritten || candidate.Verified)
                            candidate.Evidence = "观察已中断；请核对新值，重新应用并确认效果后再锁定";
                        candidate.TrialWritten = false;
                        candidate.Verified = false;
                    }
                }
                status = "观察已暂停 · 所有锁定已解除";
            }
        }
        if (firstFailure != null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    async Task RunAsync(IReadOnlyList<MemoryRegion>? scope, CancellationToken token)
    {
        var blocks = new List<Block>();
        var buffer = new byte[65536];
        long skipped = 0;
        IEnumerable<MemoryRegion> Regions() => (IEnumerable<MemoryRegion>?)scope
            ?? (memory is NativeMemorySource native ? native.RegionsWithMainExecutable() : memory.Regions());
        using var regions = Regions().GetEnumerator();
        // The iterator keeps only region metadata for the current sweep, never a process-sized snapshot.
        IEnumerator<MemoryRegion> active = regions;
        bool exhausted = false;
        long cursor = 0;
        MemoryRegion? pending = null;
        MemoryRegion? previousInScope = null;
        long snapshotBudget = options.SnapshotMiB * 1048576L;
        bool beganAtExplicitOffset = windowOffset != 0, restartAfterWrappedWindow = false;
        bool targetExited = false;
        var bulkReadCandidates = new List<Candidate>();
        double bulkCandidateIndexAt = -1;
        try
        {
            void RestartSweep()
            {
                if (!ReferenceEquals(active, regions)) active.Dispose();
                active = Regions().GetEnumerator();
                cursor = skipped = 0;
                exhausted = beganAtExplicitOffset = false;
                pending = previousInScope = null;
            }

            bool DetectTargetExit()
            {
                targetExited = !memory.IsAlive;
                return targetExited;
            }

            bool ReadFailureEndedObservation(int length)
            {
                Interlocked.Increment(ref failures);
                if (!DetectTargetExit()) return false;
                Interlocked.Add(ref readBytes, length);
                return true;
            }

            bool TrackIfDue(double now)
            {
                if (now - lastTrack < 0.5) return true;
                lastTrack = now;
                lock (gate) targetExited = !Track(now);
                return !targetExited;
            }

            void RefreshUnchangedCandidates(Block block, byte[] current, double now)
            {
                // Reuse a bounded address index at the tracking cadence, not once per small region.
                if (now - bulkCandidateIndexAt >= 0.5)
                {
                    bulkCandidateIndexAt = now;
                    bulkReadCandidates.Clear();
                    foreach (var candidate in candidates.Values) bulkReadCandidates.Add(candidate);
                    bulkReadCandidates.Sort(static (a, b) => a.Address.CompareTo(b.Address));
                }
                int low = 0, high = bulkReadCandidates.Count;
                while (low < high)
                {
                    int middle = low + (high - low) / 2;
                    if (bulkReadCandidates[middle].Address < block.Address) low = middle + 1;
                    else high = middle;
                }
                for (int index = low; index < bulkReadCandidates.Count; index++)
                {
                    var candidate = bulkReadCandidates[index];
                    ulong offset = candidate.Address - block.Address;
                    if (offset >= (ulong)block.Bytes.Length) break;
                    int size = Numbers.Size(candidate.Kind);
                    if (size > block.Bytes.Length - (int)offset || candidate.Invalid || candidate.DynamicResolver != null
                        || candidate.LastRead >= now
                        || !candidates.TryGetValue(candidate.Id, out var live) || !ReferenceEquals(live, candidate)
                        || !candidate.LastBytes.AsSpan().SequenceEqual(current.AsSpan((int)offset, size))) continue;
                    candidate.LastRead = now;
                    // Preserve unchanged history at its normal cadence without rescoring or flooding the ring.
                    if (candidate.History.Latest is { } latest && now - latest.Time >= 0.5)
                        candidate.History.Add(latest with { Time = now });
                }
            }

            async Task<bool> ReadBaseline(ulong address, int length, bool seam)
            {
                token.ThrowIfCancellationRequested();
                var bytes = new byte[length];
                if (memory.Read(address, bytes, length))
                {
                    blocks.Add(new(address, bytes, seam) { Time = clock.Elapsed.TotalSeconds });
                    Interlocked.Add(ref snapshotBytes, length);
                }
                else if (ReadFailureEndedObservation(length)) return false;
                var now = clock.Elapsed.TotalSeconds;
                if (!TrackIfDue(now)) return false;
                await Pace(length, token);
                return true;
            }

            async Task<bool> LoadWindow()
            {
                if (DetectTargetExit()) return false;
                blocks.Clear(); Interlocked.Exchange(ref snapshotBytes, 0);
                long visited = 0, rawVisited = 0, skipOffset = windowOffset;
                long tailOffset = cursor;
                ulong tailAddress = 0;
                restartAfterWrappedWindow = false;
                while (visited < snapshotBudget)
                {
                    token.ThrowIfCancellationRequested();
                    if (pending == null && !active.MoveNext())
                    {
                        // Extra seam samples can spill a small tail after an otherwise exact fit.
                        // Keep that tail and also sample the head, without comparing across the wrap.
                        if (!restartAfterWrappedWindow && !beganAtExplicitOffset && tailOffset > 0
                            && rawVisited is > 0 and <= 65536 && cursor % snapshotBudget == 0)
                        {
                            RestartSweep();
                            restartAfterWrappedWindow = true;
                            skipOffset = 0;
                            continue;
                        }
                        exhausted = true;
                        break;
                    }
                    var region = pending ?? active.Current;
                    pending=null;
                    if (region.Length is <= 0 or > 65536) throw new InvalidOperationException("扫描区块必须在 64 KiB 内。");
                    if (skipped < skipOffset) { skipped += region.Length; cursor += region.Length; continue; }
                    if (rawVisited == 0) tailAddress = region.Address;
                    if (restartAfterWrappedWindow && (cursor >= tailOffset || region.Address >= tailAddress)) break;
                    // The window containing the right side owns the seam. The carry is scope metadata only.
                    bool hasSeam = previousInScope is { Length: >= sizeof(int) } left && left.Length % sizeof(int) == 0
                        && region.Length >= sizeof(int) && region.Address >= left.Address
                        && region.Address - left.Address == (ulong)left.Length;
                    int seamBytes = hasSeam ? sizeof(long) : 0;
                    long available = snapshotBudget - visited - seamBytes;
                    if (hasSeam && available < sizeof(int)) { pending = region; break; }
                    if (restartAfterWrappedWindow)
                    {
                        available = Math.Min(available, tailOffset - cursor);
                        available = (long)Math.Min((ulong)available, tailAddress - region.Address);
                    }
                    if (available == 0 || hasSeam && available < sizeof(int)) break;
                    int length = (int)Math.Min(region.Length, available);
                    if(length<region.Length)pending=new(region.Address+(ulong)length,region.Length-length);
                    cursor += length;
                    rawVisited += length;
                    visited += length + seamBytes;
                    if (hasSeam && !await ReadBaseline(region.Address - sizeof(int), seamBytes, seam: true)) return false;
                    if (!await ReadBaseline(region.Address, length, seam: false)) return false;
                    previousInScope = new(region.Address, length);
                }
                if (restartAfterWrappedWindow)
                    lock (gate) status = "自动轮换观察中 · 本窗口同时覆盖范围末尾和开头";
                return true;
            }
            if (!await LoadWindow()) return;
            double windowStarted = clock.Elapsed.TotalSeconds;
            lock (gate)
            {
                firstWindowReady = true;
                status = "自动轮换观察中 · 已发现的候选会保留；尚未观察到的变化可能遗漏";
            }
            while (!token.IsCancellationRequested && memory.IsAlive)
            {
                foreach (var block in blocks)
                {
                    token.ThrowIfCancellationRequested();
                    var now = clock.Elapsed.TotalSeconds;
                    bool readable = memory.Read(block.Address, buffer, block.Bytes.Length);
                    if (readable)
                    {
                        bool changed = !block.Bytes.AsSpan().SequenceEqual(buffer.AsSpan(0, block.Bytes.Length));
                        lock (gate)
                        {
                            PruneNoise(now);
                            if (changed) Compare(block, buffer, now);
                        }
                        if (changed) Buffer.BlockCopy(buffer, 0, block.Bytes, 0, block.Bytes.Length);
                        block.Time = now;
                    }
                    else
                    {
                        if (ReadFailureEndedObservation(block.Bytes.Length)) return;
                        block.Time = -1;
                    }
                    if (!TrackIfDue(now)) return;
                    if (readable) lock (gate) RefreshUnchangedCandidates(block, buffer, now);
                    await Pace(block.Bytes.Length, token);
                }
                if (!TrackIfDue(clock.Elapsed.TotalSeconds)) return;
                bool rotate; lock(gate) rotate=discoveryOpen && clock.Elapsed.TotalSeconds-windowStarted>=options.WindowSeconds;
                if (rotate)
                {
                    if (exhausted || restartAfterWrappedWindow) RestartSweep();
                    skipped=cursor;
                    lock(gate) { windowOffset=cursor; status="自动轮换到后续范围 · 保留已有候选，继续发现变化"; }
                    if (!await LoadWindow()) return;
                    windowStarted = clock.Elapsed.TotalSeconds;
                    if (blocks.Count == 0 && exhausted)
                    {
                        if (DetectTargetExit()) return;
                        RestartSweep();
                        lock(gate)windowOffset=0;
                        if (!await LoadWindow()) return;
                    }
                }
                await Task.Delay(100, token);
            }
            targetExited = !token.IsCancellationRequested;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { lock (gate) status = "观察停止：" + ex.Message; }
        finally
        {
            lock (gate)
            {
                running = false;
                bisectFrozenBytes.Clear();
                if (targetExited && !token.IsCancellationRequested)
                {
                    status = "进程已退出 · 已停止写入";
                    foreach (var c in candidates.Values) c.LockedBytes = null;
                }
                else if (!memory.IsAlive || disposed)
                {
                    foreach (var c in candidates.Values) c.LockedBytes = null;
                }
            }
            blocks.Clear(); Interlocked.Exchange(ref snapshotBytes, 0);
            if (!ReferenceEquals(active,regions)) active.Dispose();
        }
    }
    void PruneNoise(double now)
    {
        if (!discoveryOpen || now-lastPrune<1) return;
        lastPrune=now;
        foreach(var key in suppressed.Where(x=>x.Value<=now).Select(x=>x.Key).ToArray()) suppressed.Remove(key);
        // Preserve confirmed fields and observations that are still usable for another pair.
        foreach(var c in candidates.Values.Where(c=>!c.Confirmed && c.EventMatches==0 &&
            (c.Invalid || (c.Changes>=8 && !RetainsPercentEvidence(c, now) && c.RecentChanges(now)>=6))).ToArray())
        {
            candidates.Remove(c.Id);
            if(suppressed.Count<options.MaxCandidates) suppressed[c.Id]=now+20;
        }
    }
    async Task Pace(int bytes, CancellationToken token)
    {
        Interlocked.Add(ref readBytes, bytes);
        nextReadDue=Math.Max(nextReadDue,clock.Elapsed.TotalSeconds-0.05)+bytes/(options.ReadMiBPerSecond*1048576.0);
        var delay=nextReadDue-clock.Elapsed.TotalSeconds;
        if(delay>=0.015)await Task.Delay((int)Math.Ceiling(delay*1000),token);
        token.ThrowIfCancellationRequested();
    }
    void Compare(Block block, byte[] current, double now)
    {
        if (block.Time < 0) return; // A failed read invalidates this block's baseline, not its data value.
        Queue<Candidate>? lowerPriority = null;
        foreach (var kind in Numbers.DefaultSearchKinds)
        {
            int size = Numbers.Size(kind);
            if (block.Seam && size != sizeof(long)) continue;
            for (int i = 0; i <= block.Bytes.Length - size; i += 4)
            {
                var old = block.Bytes.AsSpan(i, size); var fresh = current.AsSpan(i, size);
                if (old.SequenceEqual(fresh)) continue;
                var a = Numbers.Decode(old, kind); var b = Numbers.Decode(fresh, kind);
                if (!Numbers.Plausible(a) || !Numbers.Plausible(b) || a == b) continue;
                var address = block.Address + (ulong)i; var key = Key(address, kind);
                if (!candidates.TryGetValue(key, out var c))
                {
                    if (!discoveryOpen) continue;
                    if (suppressed.TryGetValue(key,out var until) && now<until) continue;
                    if (candidates.Count >= options.MaxCandidates)
                    {
                        int obsPriority = Numbers.ObservationPriority(a, b, kind);
                        bool plausibleLargeDelta = a > 0 && b > 0 && a != b && !Numbers.UnusualObservation(a, b, kind)
                            && Math.Abs(b - a) <= Math.Max(1000, a * 0.5);
                        if (obsPriority < Numbers.PreferredObservationPriority && !plausibleLargeDelta) continue;
                        // Build the replacement queue at most once per block, never sort the pool per value.
                        lowerPriority ??= new(candidates.Values.Where(candidate => !candidate.Preferred
                            && !RetainsPercentEvidence(candidate, now)).OrderBy(candidate => candidate.Score));
                        Candidate? victim=null;
                        while(lowerPriority.TryDequeue(out var next))
                            if(candidates.ContainsKey(next.Id) && !next.Preferred
                                && (obsPriority >= Numbers.PreferredObservationPriority || next.Score < 0))
                            { victim=next; break; }
                        if (victim==null) { status="优先候选池已满 · 继续回收持续噪声；部分新变化可能遗漏"; continue; }
                        candidates.Remove(victim.Id);
                    }
                    c = new() { Id = key, Address = address, Kind = kind };
                    c.History.Add(new(block.Time, Numbers.Format(old, kind), a)); c.LastBytes=old.ToArray(); c.LastRead=block.Time; candidates.Add(key, c);
                }
                Observe(c, fresh, now);
            }
        }
    }
    double Observe(Candidate c, ReadOnlySpan<byte> bytes, double now)
    {
        bool changed = !bytes.SequenceEqual(c.LastBytes);
        var sample = !changed && c.History.Latest is { } previous
            ? previous with { Time = now }
            : new Observation(now, Numbers.Format(bytes, c.Kind), Numbers.Decode(bytes, c.Kind));
        if (!c.Invalid && c.LastBytes.Length > 0 && changed)
        {
            c.Changes++;
            var change = new ValueChange(new(c.LastRead, Numbers.Format(c.LastBytes, c.Kind), Numbers.Decode(c.LastBytes, c.Kind)), sample);
            AdvanceRoundedPercentMatch(c, change);
            c.LastChange = change;
            c.PairedObservedChange = c.DirectionObservedChange = null;
        }
        if (changed) c.LastBytes = bytes.ToArray();
        c.LastRead = now;
        c.Invalid = false;
        c.NumericPriority = Numbers.ObservationPriority(c.LastChange?.Before.Number ?? sample.Number, sample.Number, c.Kind);
        c.History.Add(sample);
        return sample.Number;
    }
    void InvalidateCandidateRead(Candidate c)
    {
        c.ObservedBinding = null;
        c.ObservedShapeRank = null;
        c.PairedObservedChange = c.DirectionObservedChange = c.LastChange = null;
        c.PercentObservedChange = null;
        if (!c.Invalid) c.History.Clear();
        if (c.Confirmed && !c.Invalid)
        {
            c.ReadGeneration = ++confirmedBindingSequence;
            c.RequiresReconfirmation = true;
            c.LastMarkedChange = -1;
            c.EventMatches = c.Changes = 0;
            c.Evidence = "字段读取中断，锁定已停止。读数恢复后请重新核对和确认。";
        }
        c.Invalid = true;
        c.LockedBytes = null;
        c.TrialWritten = c.Verified = false;
    }

    async Task RunLockPulseAsync(CancellationToken token)
    {
        var buffer = new byte[sizeof(long)];
        try
        {
            while (!token.IsCancellationRequested && memory.IsAlive)
            {
                bool hasPendingWork;
                lock (gate)
                {
                    if (disposed) break;
                    hasPendingWork = bisectFrozenBytes.Count > 0 || candidates.Values.Any(c => c.LockedBytes != null);
                }
                if (!hasPendingWork)
                {
                    if (!memory.IsAlive) break;
                    await Task.Delay(50, token);
                    continue;
                }
                // Enumerate modules outside lock(gate) so a slow module lookup never blocks UI operations (Confirm/Export/Snapshot).
                IReadOnlyList<ModuleInfo> pulseModules = memory.Modules;
                bool hasAnyLocked;
                bool alive;
                lock (gate)
                {
                    if (disposed) break;
                    alive = PulseLockedCandidatesLocked(buffer, clock.Elapsed.TotalSeconds, pulseModules, out hasAnyLocked);
                }
                if (!alive) break;
                await Task.Delay(hasAnyLocked ? 2 : 50, token);
            }
            if (!memory.IsAlive || disposed)
            {
                lock (gate)
                {
                    if (!memory.IsAlive && !disposed)
                    {
                        RetireExactSearch();
                        running = false;
                        firstWindowReady = false;
                        exactSearching = false;
                        status = "进程已退出 · 已停止写入";
                    }
                    bisectFrozenBytes.Clear();
                    foreach (var c in candidates.Values) c.LockedBytes = null;
                }
                try { cancellation?.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            lock (gate)
            {
                bisectFrozenBytes.Clear();
                foreach (var c in candidates.Values) c.LockedBytes = null;
                status = "锁定脉冲异常已安全停锁：" + ex.Message;
            }
        }
    }

    bool? antiCheatWriteClean;
    long lastAntiCheatInspectMs;
    const long AntiCheatPulseRecheckMs = 1_000;

    bool IsWritePermittedByAntiCheatLocked(bool forceInspect, IReadOnlyList<ModuleInfo>? preReadModules = null)
    {
        long nowMs = Environment.TickCount64;
        var mods = preReadModules ?? memory.Modules;
        if (AntiCheatPreflight.HasLoadedModule(mods))
        {
            antiCheatWriteClean = false;
            lastAntiCheatInspectMs = nowMs;
            return false;
        }
        if (memory is not NativeMemorySource)
            return true;
        if (antiCheatWriteClean == null || forceInspect || nowMs - lastAntiCheatInspectMs >= AntiCheatPulseRecheckMs)
        {
            antiCheatWriteClean = AntiCheatPreflight.Inspect(memory.ExecutablePath, mods).Level == AntiCheatEvidenceLevel.NotObserved;
            lastAntiCheatInspectMs = nowMs;
        }
        return antiCheatWriteClean == true;
    }

    void EnsureWritePermittedLocked()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!IsWritePermittedByAntiCheatLocked(forceInspect: true))
        {
            bisectFrozenBytes.Clear();
            foreach (var c in candidates.Values) c.LockedBytes = null;
            throw new InvalidOperationException("检测到反作弊组件，写入、锁定与试冻已阻止。");
        }
    }

    bool PulseLockedCandidatesLocked(byte[] buffer, double now, IReadOnlyList<ModuleInfo> pulseModules, out bool hasAnyLocked)
    {
        hasAnyLocked = false;
        if (disposed || !memory.IsAlive) return false;
        if (!IsWritePermittedByAntiCheatLocked(forceInspect: false, preReadModules: pulseModules))
        {
            bisectFrozenBytes.Clear();
            foreach (var c in candidates.Values) c.LockedBytes = null;
            status = "检测到反作弊组件，已解除全部锁定与试冻。";
            return true;
        }
        foreach (var c in candidates.Values)
        {
            if (c.LockedBytes is null) continue;
            hasAnyLocked = true;
            int length = Numbers.Size(c.Kind);
            if (!TryResolveCandidateAddress(c, out ulong liveAddress))
            {
                if (c.DynamicResolver != null)
                {
                    c.DynamicUnavailable = true;
                    continue;
                }
                liveAddress = c.Address;
            }
            else if (c.DynamicResolver != null)
            {
                c.DynamicUnavailable = false;
            }
            Interlocked.Add(ref readBytes, length);
            if (!memory.Read(liveAddress, buffer, length))
            {
                Interlocked.Increment(ref failures);
                if (!memory.IsAlive) return false;
                if (c.DynamicResolver != null)
                {
                    c.DynamicUnavailable = true;
                    continue;
                }
                InvalidateCandidateRead(c);
                continue;
            }
            var bytes = buffer.AsSpan(0, length);
            if (bytes.SequenceEqual(c.LastBytes) && !c.Invalid)
            {
                c.LastRead = now;
                if (c.History.Latest is null || now - c.History.Latest.Time >= 0.5)
                    c.History.Add(new Observation(now, Numbers.Format(bytes, c.Kind), Numbers.Decode(bytes, c.Kind)));
            }
            else
            {
                Observe(c, bytes, now);
            }
            if (!EnforceCandidateLock(c, bytes, liveAddress, buffer)) return false;
        }
        if (bisectFrozenBytes.Count > 0)
        {
            List<string>? drop = null;
            foreach (var pair in bisectFrozenBytes)
            {
                if (!candidates.TryGetValue(pair.Key, out var c) || c.LockedBytes != null)
                {
                    (drop ??= new()).Add(pair.Key);
                    continue;
                }
                hasAnyLocked = true;
                var frozenEntry = pair.Value;
                int length = frozenEntry.Bytes.Length;
                if (length <= 0 || length > buffer.Length
                    || !TryResolveCandidateAddress(c, out ulong liveAddress)
                    || liveAddress != frozenEntry.FrozenAddress)
                {
                    (drop ??= new()).Add(pair.Key);
                    continue;
                }
                Interlocked.Add(ref readBytes, length);
                if (!memory.Read(liveAddress, buffer, length))
                {
                    Interlocked.Increment(ref failures);
                    if (!memory.IsAlive) return false;
                    (drop ??= new()).Add(pair.Key);
                    continue;
                }
                var bytes = buffer.AsSpan(0, length);
                if (!bytes.SequenceEqual(frozenEntry.Bytes))
                {
                    bool written = memory.Write(liveAddress, frozenEntry.Bytes);
                    bool readable = written && memory.Read(liveAddress, buffer, length);
                    if (!memory.IsAlive) return false;
                    if (readable)
                        Observe(c, buffer.AsSpan(0, length), clock.Elapsed.TotalSeconds);
                    else
                        (drop ??= new()).Add(pair.Key);
                }
            }
            if (drop != null)
            {
                foreach (string id in drop)
                    bisectFrozenBytes.Remove(id);
            }
        }
        return true;
    }

    enum TrackingPriority { Changes, ExactConfirmed, ExactMatches }

    bool Track(double now, TrackingPriority preference = TrackingPriority.Changes)
    {
        if (!memory.IsAlive) return false;
        int order = 0;
        bool preferExact = preference == TrackingPriority.ExactMatches;
        foreach (var candidate in candidates.Values)
        {
            bool preferred = preferExact ? exactDisplayedIds?.Contains(candidate.Id) == true : candidate.Confirmed;
            bool locked = candidate.LockedBytes != null;
            int tier = locked ? 2 : preferred ? 1 : 0;
            // Exact results no longer have bulk reads. Read the longest-waiting
            // current result first, without letting a failed read monopolize a slot.
            double refreshOrder = preferExact && preferred && !locked
                ? -Math.Max(candidate.LastRead, candidate.LastExactTrackAttempt) : 0;
            var pair = candidate.PairedObservedChange != null || candidate.PercentObservedChange != null
                ? ObservedPairRank(candidate, RecentObservedPair(candidate, now), now) : default;
            if (pair.Evidence == 0 && RetainsPercentEvidence(candidate, now))
                pair = (1, 0);
            var priority = (tier, refreshOrder, pair.Evidence, pair.PercentMatches, candidate.Score, --order);
            if (trackingQueue.Count < options.MaxTracked) trackingQueue.Enqueue(candidate, priority);
            else trackingQueue.EnqueueDequeue(candidate, priority);
        }

        // Drain the bounded queue in reverse so the strongest fields still read first.
        var tracked = new Candidate[trackingQueue.Count];
        for (int index = tracked.Length - 1; index >= 0; index--) tracked[index] = trackingQueue.Dequeue();
        var buffer = new byte[sizeof(long)];
        foreach (var c in tracked)
        {
            if (preference != TrackingPriority.Changes && exactDisplayedIds?.Contains(c.Id) == true)
                c.LastExactTrackAttempt = now;
            int length = Numbers.Size(c.Kind);
            if (!TryResolveCandidateAddress(c, out ulong liveAddress))
            {
                if (c.DynamicResolver != null)
                {
                    c.DynamicUnavailable = true;
                    continue;
                }
                liveAddress = c.Address;
            }
            else if (c.DynamicResolver != null)
            {
                c.DynamicUnavailable = false;
            }
            Interlocked.Add(ref readBytes, length);
            if (!memory.Read(liveAddress, buffer, length))
            {
                Interlocked.Increment(ref failures);
                if (!memory.IsAlive) return false;
                if (c.DynamicResolver != null)
                {
                    c.DynamicUnavailable = true;
                    continue;
                }
                InvalidateCandidateRead(c);
                continue;
            }
            var bytes = buffer.AsSpan(0, length);
            double value = Observe(c, bytes, now);
            if (!c.Confirmed && !Numbers.Plausible(value)) { c.EventMatches=0; c.Name="异常变化 · 待排除"; c.Evidence="超出常见范围，不作为受伤依据"; }
            if (!EnforceCandidateLock(c, bytes, liveAddress, buffer)) return false;
        }
        return true;
    }

    bool EnforceCandidateLock(Candidate c, ReadOnlySpan<byte> liveBytes, ulong liveAddress, byte[] buffer)
    {
        if (c.LockedBytes is not { } target) return true;
        if (liveBytes.SequenceEqual(target))
        {
            if (c.MirrorAddresses is { Length: > 0 })
                SyncMirrorAddressesLocked(c, liveAddress, liveBytes, target, isLockPulse: true);
            return true;
        }
        if (disposed || !IsWritePermittedByAntiCheatLocked(forceInspect: false))
        {
            c.LockedBytes = null;
            bisectFrozenBytes.Clear();
            c.Evidence = "检测到反作弊组件，已解除锁定。";
            return true;
        }

        if (c.LockMode != ScalarLockMode.Fixed)
        {
            if (c.Kind == NumberKind.Int64 && liveBytes.Length == 8 && target.Length == 8)
            {
                long currI64 = BitConverter.ToInt64(liveBytes);
                long lockedI64 = BitConverter.ToInt64(target);
                if ((c.LockMode == ScalarLockMode.AllowIncrease && currI64 > lockedI64)
                    || (c.LockMode == ScalarLockMode.AllowDecrease && currI64 < lockedI64))
                {
                    c.LockedBytes = liveBytes.ToArray();
                    return true;
                }
            }
            else
            {
                double curr = Numbers.Decode(liveBytes, c.Kind);
                double lockedVal = Numbers.Decode(target, c.Kind);
                if (double.IsFinite(curr) && double.IsFinite(lockedVal))
                {
                    if (c.LockMode == ScalarLockMode.AllowIncrease && curr > lockedVal)
                    {
                        c.LockedBytes = liveBytes.ToArray();
                        return true;
                    }
                    if (c.LockMode == ScalarLockMode.AllowDecrease && curr < lockedVal)
                    {
                        c.LockedBytes = liveBytes.ToArray();
                        return true;
                    }
                }
            }
        }

        int length = target.Length;
        bool written = memory.Write(liveAddress, target);
        if (written && c.MirrorAddresses is { Length: > 0 })
            SyncMirrorAddressesLocked(c, liveAddress, liveBytes, target, isLockPulse: true);
        bool readable = written && memory.Read(liveAddress, buffer, length);
        if (readable && buffer.AsSpan(0, length).SequenceEqual(target))
        {
            Observe(c, buffer.AsSpan(0, length), clock.Elapsed.TotalSeconds);
            return true;
        }
        if (!memory.IsAlive) return false;
        if (written && !readable)
        {
            Interlocked.Increment(ref failures);
            InvalidateCandidateRead(c);
            c.Evidence = "锁定写入后未取得回读，已解除。请重新核对和确认。";
        }
        else
        {
            c.LockedBytes = null;
            if (!c.AdaptivePromoted)
                c.Verified = c.TrialWritten = false;
            c.Evidence = "锁定写入或回读失败，已解除；请重新应用并核对效果";
        }
        return true;
    }
    public static string Key(ulong address, NumberKind kind) => $"{address:X}:{kind}";
    public int CountHiddenByNoise(bool groupTypes = false, bool includeLowPriority = true,
        ScanCandidateFilter? filter = null, HudNumericEvidence? hud = null)
    {
        if (filter == null || !filter.HideNoise) return 0;
        var withoutNoise = filter with { HideNoise = false };
        int shown = Views(groupTypes, null, includeLowPriority, filter, hud, maxRows: 4096).Count;
        int unhidden = Views(groupTypes, null, includeLowPriority, withoutNoise, hud, maxRows: 4096).Count;
        return Math.Max(0, unhidden - shown);
    }

    public IReadOnlyList<CandidateView> Views(bool groupTypes=false, string? preferredId=null, bool includeLowPriority=true,
        ScanCandidateFilter? filter=null, HudNumericEvidence? hud=null, int maxRows = 128)
    {
        lock (gate)
        {
            double now = clock.Elapsed.TotalSeconds;
            string Before(Candidate c, double seconds) => c.History.At(now, seconds) is { } s ? $"{s.Text}（{now-s.Time:F1}s前）" : "— 历史不足";
            VisualHudAnchor? Hud(Candidate c) => hud != null && !c.Invalid && HasFreshRead(c, now)
                ? hud.Match(c.Kind, c.LastBytes) : null;
            var arithmeticNoise = exactDisplayedIds == null
                ? NativeBlueprintInstanceFinder.FindArithmeticNoiseAddresses(
                    candidates.Values
                        .Where(c => !c.Confirmed && !c.Invalid && c.LastChange is not null
                            && c.Kind is NumberKind.Int16 or NumberKind.UInt16 or NumberKind.Int32 or NumberKind.Int64)
                        .Select(c => (c.Address, (long)Math.Truncate(c.LastChange!.After.Number), (long)Math.Truncate(c.LastChange!.Before.Number)))
                        .ToArray())
                : [];
            var ordered = candidates.Values.Where(c => exactDisplayedIds == null || exactDisplayedIds.Contains(c.Id) || c.RequiresReconfirmation)
                .OrderBy(c => !c.Confirmed && Hud(c) == null && arithmeticNoise.Contains(c.Address) ? 1 : 0)
                .ThenByDescending(c => Hud(c)?.ConfidenceWeight ?? 0).ThenByDescending(c => c.Score).ThenBy(c => c.Address).ToArray();
            var groups = groupTypes
                ? ordered.GroupBy(c=>(c.Address, Value:Numbers.Format(c.LastBytes,c.Kind), c.Invalid)).Select(g=>g.ToArray())
                : ordered.Select(c=>new[]{c});
            string keyword = filter?.Keyword?.Trim() ?? "";
            bool MatchesFilter(Candidate c)
            {
                if (filter == null) return true;
                bool fresh = HasFreshRead(c, now);
                return filter.AllowsValue(c.Kind, c.LastBytes, fresh, c.LastChange != null)
                    && (keyword.Length == 0 || c.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || c.Evidence.Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || c.Kind.ToString().Contains(keyword, StringComparison.OrdinalIgnoreCase)
                        || (fresh && Numbers.Format(c.LastBytes, c.Kind).Contains(keyword, StringComparison.OrdinalIgnoreCase)));
            }

            int takeLimit = Math.Max(1, maxRows);
            return groups.Where(group => includeLowPriority || group.Any(c => c.Preferred || Hud(c) != null))
                .Select(group => (Group: group, Match: group.FirstOrDefault(MatchesFilter)))
                .Where(row => row.Match != null).Take(takeLimit).Select(row =>
            {
                // Presentation filters must not erase alternate interpretations of a grouped value.
                var group = row.Group;
                var c = group.FirstOrDefault(x => x.Id == preferredId
                    && (filter?.RequiresCurrentSample != true || MatchesFilter(x))) ?? row.Match!;
                var anchor = Hud(c);
                string loc = MemoryContextInspector.FormatLocation(memory, c.Address);
                bool isStatic = loc.Contains("+0x", StringComparison.Ordinal);
                bool justChanged = c.LastChange is { } lc && (now - lc.After.Time) <= 1.5;
                string firstVal = c.History.All().FirstOrDefault()?.Text ?? (c.LastBytes.Length > 0 ? Numbers.Format(c.LastBytes, c.Kind) : "—");
                string prevVal = c.LastChange?.Before.Text ?? firstVal;
                return new CandidateView(
                c.Id, c.Name, Before(c,3), Before(c,1), !HasFreshRead(c, now) ? "— 采样过期" : Numbers.Format(c.LastBytes, c.Kind),
                c.Invalid ? "失效" : c.RequiresReconfirmation ? "读数已恢复 · 待重新确认" : c.LockedBytes != null ? "锁定中（高频 2ms）" : c.Verified ? "效果已确认" : c.TrialWritten ? "已写入" : c.Confirmed ? "已加入 · 可直接应用/锁定" : "候选",
                (anchor == null ? "" : HudNumericEvidence.Describe(anchor) + " · ") + c.Evidence
                    + (!c.Confirmed && arithmeticNoise.Contains(c.Address) ? " · 疑似等差/帧坐标序列（已自动降权）" : "")
                    +(group.Length>1?"；同地址存在多种类型解释，默认使用主类型":""), $"{string.Join(" / ",group.Select(x=>x.Kind))} · {loc}", c.Score,
                c.LastChange is {} change ? $"{change.Before.Text} → {change.After.Text}（{now-change.After.Time:F1}s前采到）" : "— 尚无变化",
                group.Select(x => new CandidateType(x.Id, x.RequiresReconfirmation ? $"{x.Kind} · 待重新确认" : x.Kind.ToString())).ToArray())
                {
                    RequiresReconfirmation = c.RequiresReconfirmation,
                    HudPriority = anchor?.ConfidenceWeight ?? 0,
                    HudToken = anchor?.DisplayToken,
                    Address = c.Address,
                    Location = loc,
                    IsStaticAddress = isStatic,
                    ValueJustChanged = justChanged,
                    PreviousValue = prevVal,
                    FirstValue = firstVal
                };
            }).ToArray();
        }
    }
    public int FilterCurrent(string text) => FilterCurrent(text, roundUp: false);

    public int FilterCurrent(string text, bool roundUp) =>
        FilterCurrent(text, roundUp, keepWatchingOnMiss: false).Count;

    public (int Count, string Status, bool Matched) FilterCurrent(string text, bool roundUp, bool keepWatchingOnMiss)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw new FormatException("请输入有效数字。");
        if (text.Contains('/'))
        {
            var (percent, capacity) = ParsePercentWithCapacity(text);
            if (roundUp && decimal.Truncate(percent) != percent)
                throw new FormatException("按画面向上取整筛选时，请填写画面显示的整数百分比。");
            var bounds = PercentBounds.From(percent, capacity);
            return NarrowCurrent(candidate =>
                MatchesObservedPercent(Numbers.Decode(candidate.LastBytes, candidate.Kind), bounds, candidate.Kind, roundUp),
                keepWatchingOnMiss);
        }

        int? displayed = ReadDisplayedInteger(text, roundUp);
        var culture = CultureInfo.InvariantCulture;
        if (!double.TryParse(text, NumberStyles.Float, culture, out var wanted) || !double.IsFinite(wanted))
            throw new FormatException("请输入有效数字。");
        bool isInteger = long.TryParse(text, NumberStyles.Float, culture, out var wantedInteger);

        bool Matches(Candidate candidate)
        {
            return candidate.Kind switch
            {
                NumberKind.Byte => isInteger && candidate.LastBytes[0] == wantedInteger,
                NumberKind.Int16 => isInteger && BitConverter.ToInt16(candidate.LastBytes) == wantedInteger,
                NumberKind.UInt16 => isInteger && BitConverter.ToUInt16(candidate.LastBytes) == wantedInteger,
                NumberKind.Int32 => isInteger && BitConverter.ToInt32(candidate.LastBytes) == wantedInteger,
                NumberKind.Int64 => isInteger && BitConverter.ToInt64(candidate.LastBytes) == wantedInteger,
                _ => MatchesFloating(Numbers.Decode(candidate.LastBytes, candidate.Kind))
            };
        }

        bool MatchesFloating(double raw) => displayed is { } upper
            ? raw > upper - 1.0 && raw <= upper
            : Numbers.Same(raw, wanted);

        return NarrowCurrent(Matches, keepWatchingOnMiss);
    }

    (int Count, string Status, bool Matched) NarrowCurrent(Func<Candidate, bool> matches, bool keepWatchingOnMiss)
    {
        lock (gate)
        {
            if(exactHits!=null || exactSearching)throw new InvalidOperationException("全范围数值模式请使用缩小结果，以检查全部匹配。");
            double now = clock.Elapsed.TotalSeconds;
            bool ready = NumericReadsReady;
            bool matched = false;
            var discarded = new List<string>();
            foreach (var candidate in candidates.Values)
            {
                if (candidate.Confirmed) continue;
                if (ready && HasFreshRead(candidate, now) && candidate.LastBytes.Length == Numbers.Size(candidate.Kind)
                    && matches(candidate))
                    matched = true;
                else
                    discarded.Add(candidate.Id);
            }
            if (!matched && keepWatchingOnMiss)
            {
                status = "本轮没有吻合的当前实读 · 保留已有候选";
                return (candidates.Count, status, false);
            }
            discoveryOpen = false;
            foreach (string id in discarded) candidates.Remove(id);
            status = $"筛选后 {candidates.Count} 项。重新观察可重新发现。";
            return (candidates.Count, status, matched);
        }
    }

    public string FilterObservedChange(string beforeText, string afterText, bool roundUp)
        => FilterObservedPair(beforeText, afterText, roundUp).Status;

    public (string Status, bool Matched) FilterObservedPair(string beforeText, string afterText, bool roundUp)
    {
        beforeText = beforeText?.Trim() ?? "";
        afterText = afterText?.Trim() ?? "";
        if (beforeText.Contains('/') || afterText.Contains('/'))
        {
            var beforeSample = ParsePercentWithCapacity(beforeText);
            var afterSample = ParsePercentWithCapacity(afterText);
            return FilterObservedPercentChange(beforeSample.Percent, afterSample.Percent, roundUp,
                (beforeSample.Capacity, afterSample.Capacity));
        }

        bool beforePercent = HasPercentSuffix(beforeText), afterPercent = HasPercentSuffix(afterText);
        if (beforePercent != afterPercent)
            throw new FormatException("百分比前后值都要带百分号，例如 80%→65%。");
        if (beforePercent)
            return FilterObservedPercentChange(ParseObservedPercent(beforeText[..^1]),
                ParseObservedPercent(afterText[..^1]), roundUp);

        var culture = CultureInfo.InvariantCulture;
        if (!double.TryParse(beforeText, NumberStyles.Float, culture, out double before)
            || !double.TryParse(afterText, NumberStyles.Float, culture, out double after)
            || !Numbers.Plausible(before) || !Numbers.Plausible(after) || before == after)
            throw new FormatException("请输入不同的前后值，例如 700→640。");
        if (roundUp && (Math.Ceiling(before) != before || Math.Ceiling(after) != after))
            throw new FormatException("按画面向上取整筛选时，请填写画面显示的整数前后值。");

        lock (gate)
        {
            EnsureObservedPairFilterAvailable();

            double now = clock.Elapsed.TotalSeconds;
            bool Matches(double raw, double shown) => roundUp ? Math.Ceiling(raw) == shown : Numbers.Same(raw, shown);
            var matches = candidates.Values.Where(candidate => !candidate.Confirmed
                && RecentObservedPair(candidate, now) is { } change
                && Matches(change.Before.Number, before)
                && Matches(change.After.Number, after)).ToArray();
            if (matches.Length == 0)
            {
                status = "本轮未采到吻合的前后值 · 继续观察已有范围和候选";
                return (status, false);
            }

            discoveryOpen = false;
            foreach (var candidate in matches)
            {
                candidate.PairedObservedChange = candidate.LastChange;
                candidate.PairedObservationRounded = roundUp;
            }
            var keep = matches.Select(candidate => candidate.Id).ToHashSet();
            foreach (var candidate in candidates.Values.Where(candidate => !candidate.Confirmed
                && !keep.Contains(candidate.Id)).ToArray())
                candidates.Remove(candidate.Id);
            int groups = matches.Select(candidate => candidate.Address).Distinct().Count();
            status = $"前后值吻合 {groups} 组 · 属性归属待核对";
            return (status, true);
        }
    }

    static bool HasPercentSuffix(string value) => value.EndsWith('%') || value.EndsWith('％');

    ValueChange? RecentObservedPair(Candidate candidate, double now) => HasFreshRead(candidate, now)
        && candidate.LastChange is { } change && change.Before.Time >= trackingStarted
        && now - change.After.Time <= RecentTransitionSeconds ? change : null;

    // Preserve earlier evidence and one following transition for corroboration and refresh priority.
    static bool RetainsPercentEvidence(Candidate candidate, double now) => !candidate.Invalid
        && candidate.PercentObservedChange is { } previous
        && (candidate.Changes - previous.ChangeCount) is 0 or 1
        && now - previous.Samples.After.Time <= RecentTransitionSeconds;

    void EnsureObservedPairFilterAvailable()
    {
        if (exactHits != null || exactSearching)
            throw new InvalidOperationException("全范围数值模式请用「缩小结果」。");
        if (!running)
            throw new InvalidOperationException("请在通用变化观察运行时核对前后值。");
    }

    static decimal ParseObservedPercent(string value)
    {
        if (!decimal.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal percent)
            || percent is < 0 or > 100)
            throw new FormatException("请输入 0% 到 100% 范围内的百分比。");
        return percent;
    }

    static (decimal Percent, decimal Capacity) ParsePercentWithCapacity(string text)
    {
        if (text.Split('/', StringSplitOptions.TrimEntries) is not [var percent, var capacity]
            || !HasPercentSuffix(percent)
            || !decimal.TryParse(capacity, NumberStyles.Float, CultureInfo.InvariantCulture, out decimal cap)
            || cap is <= 0 or > 1_000_000_000m)
            throw new FormatException("请为百分比填写已知的对应容量，例如 48%/25。容量须大于零。");
        return (ParseObservedPercent(percent[..^1]), cap);
    }

    readonly record struct PercentBounds(decimal Lower, decimal Upper)
    {
        public static PercentBounds From(decimal percent, decimal capacity) =>
            new((percent - 1) * capacity / 100, percent * capacity / 100);

        public (double Lower, double Upper) RoundedInterval(NumberKind kind) => kind switch
        {
            NumberKind.Float32 => ((float)Lower, (float)Upper),
            NumberKind.Float64 => ((double)Lower, (double)Upper),
            // The bounds are one billion or less, so integer comparisons remain exact in double.
            _ => ((double)decimal.Floor(Lower), (double)decimal.Floor(Upper))
        };
    }

    (string Status, bool Matched) FilterObservedPercentChange(decimal before, decimal after, bool roundUp,
        (decimal Before, decimal After)? capacities = null)
    {
        if (before == after && capacities?.Before == capacities?.After)
            throw new FormatException("请填写有变化的画面百分比或已知容量。");
        if (roundUp && (decimal.Truncate(before) != before || decimal.Truncate(after) != after))
            throw new FormatException("按画面向上取整筛选时，请填写画面显示的整数百分比。");

        var beforeValue = PercentBounds.From(before, capacities?.Before ?? 100m);
        var afterValue = PercentBounds.From(after, capacities?.After ?? 100m);
        var beforeRatio = PercentBounds.From(before, 1m);
        var afterRatio = PercentBounds.From(after, 1m);
        bool sameQuantity = capacities != null && !roundUp && beforeValue.Upper == afterValue.Upper;
        lock (gate)
        {
            EnsureObservedPairFilterAvailable();
            if (sameQuantity)
            {
                status = "换算后的存储量没有变化 · 保留候选";
                return (status, false);
            }

            var matches = new List<(Candidate Candidate, ObservedPercentEvidence Evidence)>();
            long query = lastPercentQuery + 1;
            double now = clock.Elapsed.TotalSeconds;
            double earliest = Math.Max(trackingStarted, now - RecentTransitionSeconds);
            foreach (var candidate in candidates.Values)
            {
                if (candidate.Confirmed || RecentObservedPair(candidate, now) is not { } change)
                    continue;
                var previous = candidate.PercentObservedChange;
                if (previous is { } existing && ReferenceEquals(existing.LiveChange, change)
                    && now - existing.Samples.After.Time <= RecentTransitionSeconds
                    && existing.Match.Before == before && existing.Match.After == after
                    && existing.Match.Rounded == roundUp && existing.Match.Capacities == capacities)
                {
                    matches.Add((candidate, existing with { Query = query }));
                    continue;
                }

                var valueSamples = MatchPercentSamples(candidate, change, beforeValue, afterValue, roundUp, earliest);
                var ratioSamples = capacities == null && (candidate.Kind is NumberKind.Float32 or NumberKind.Float64)
                    ? MatchPercentSamples(candidate, change, beforeRatio, afterRatio, roundUp, earliest) : null;
                // Report both representations only when the same actual samples support them.
                var samples = valueSamples == null || ratioSamples != null && ratioSamples.Before.Time > valueSamples.Before.Time
                    ? ratioSamples : valueSamples;
                if (samples == null) continue;
                var match = new ObservedPercentMatch(before, after,
                    capacities == null && valueSamples?.Before == samples.Before, ratioSamples?.Before == samples.Before, roundUp)
                    { Capacities = capacities };
                int pairs = CountPercentMatches(previous, samples, match, candidate.Changes, now);
                matches.Add((candidate, new(samples, change, match with { MatchedPairs = pairs }, candidate.Changes, query)));
            }
            string description = capacities == null ? "百分比前后值" : "按已知容量换算的存储前后值";
            if (matches.Count == 0)
            {
                status = $"本轮未采到吻合的{description} · 保留候选";
                return (status, false);
            }

            // Keep other candidates' observations for later comparisons without labeling them as matches to this query.
            lastPercentQuery = query;
            var addresses = new HashSet<ulong>();
            foreach (var (candidate, evidence) in matches)
            {
                candidate.PercentObservedChange = evidence;
                addresses.Add(candidate.Address);
            }
            status = $"{description}吻合 {addresses.Count} 组 · 属性归属待核对";
            return (status, true);
        }
    }

    static ValueChange? MatchPercentSamples(Candidate candidate, ValueChange latest, PercentBounds before, PercentBounds after,
        bool rounded, double earliest)
    {
        if (!MatchesObservedPercent(latest.After.Number, after, candidate.Kind, rounded)) return null;
        if (latest.Before.Number != latest.After.Number && MatchesObservedPercent(latest.Before.Number, before, candidate.Kind, rounded))
            return latest;
        if (!rounded) return null;

        // Only cross the last boundary into the current displayed interval. An intervening
        // sample outside that interval must itself match the reported starting value.
        Observation? boundary = null;
        foreach (var sample in candidate.History.All())
            if (sample.Time >= earliest && sample.Time < latest.After.Time
                && !MatchesObservedPercent(sample.Number, after, candidate.Kind, roundUp: true))
                boundary = sample;
        return boundary != null && MatchesObservedPercent(boundary.Number, before, candidate.Kind, roundUp: true)
            ? new(boundary, latest.After) : null;
    }

    static void AdvanceRoundedPercentMatch(Candidate candidate, ValueChange change)
    {
        if (candidate.PercentObservedChange is not { Match.Rounded: true } evidence
            || !ReferenceEquals(candidate.LastChange, evidence.LiveChange)
            || change.After.Time - evidence.Samples.After.Time > RecentTransitionSeconds)
            return;

        var match = evidence.Match;
        bool Matches(decimal scale) => MatchesObservedPercent(change.After.Number, PercentBounds.From(match.After, scale),
            candidate.Kind, roundUp: true);
        bool sameDisplay = match.Capacities is { } capacity ? Matches(capacity.After)
            : (!match.Direct || Matches(100m)) && (!match.Ratio || Matches(1m));
        if (sameDisplay)
            candidate.PercentObservedChange = evidence with { LiveChange = change, ChangeCount = candidate.Changes };
    }

    static int CountPercentMatches(ObservedPercentEvidence? previous, ValueChange samples, ObservedPercentMatch match,
        int changeCount, double now)
    {
        if (previous is not { } earlier) return 1;

        bool sharedScale = earlier.Match.Capacities?.After == match.Capacities?.Before
            && (match.Capacities != null || earlier.Match.Direct && match.Direct || earlier.Match.Ratio && match.Ratio);
        bool sameDisplay = earlier.Match.After == match.Before && earlier.Match.Rounded == match.Rounded;
        bool distinctPair = (earlier.Match.Before != match.After || earlier.Match.Capacities?.Before != match.Capacities?.After)
            && earlier.Samples.Before.Number != samples.After.Number;
        bool continuousRead = earlier.ChangeCount == changeCount - 1 && earlier.LiveChange.After.Time <= samples.Before.Time
            && earlier.LiveChange.After.Time < samples.After.Time && earlier.LiveChange.After.Number == samples.Before.Number
            && now - earlier.Samples.After.Time <= RecentTransitionSeconds;
        return sharedScale && sameDisplay && distinctPair && continuousRead ? 2 : 1;
    }

    static bool MatchesObservedPercent(double raw, PercentBounds bounds, NumberKind kind, bool roundUp)
    {
        if (raw < 0) return false;
        if (roundUp)
        {
            var (lower, upper) = bounds.RoundedInterval(kind);
            return raw > lower && raw <= upper;
        }
        return kind switch
        {
            NumberKind.Float32 => raw == (float)bounds.Upper,
            NumberKind.Float64 => raw == (double)bounds.Upper,
            _ => (decimal)raw == bounds.Upper
        };
    }

    public int MarkEvent(string eventName, bool increased) => MarkEvent(eventName, increased, keepWatching: false);

    public int MarkEvent(string eventName, bool increased, bool keepWatching)
        => MarkObservedDirection(eventName, increased, keepWatching).Count;

    public (int Count, bool Matched) MarkObservedDirection(string eventName, bool increased, bool keepWatching)
    {
        lock (gate)
        {
            if (exactSearching) throw new InvalidOperationException("数值查找尚未完成，请等待进度结束。");
            if (exactHits != null) throw new InvalidOperationException("全范围数值模式请填新的当前值，再点缩小结果；事件按钮用于变化观察模式。");
            if (keepWatching && (!running || !memory.IsAlive))
            {
                status = "当前观察未运行；已保留候选。";
                return (candidates.Count, false);
            }

            double now = clock.Elapsed.TotalSeconds;
            var matches = candidates.Values.Where(c => !c.Invalid && (!keepWatching || !c.Confirmed)
                && c.LastChange is { } change && change.After.Time > c.LastMarkedChange
                && change.Before.Time >= trackingStarted && change.After.Time >= trackingStarted
                && now - change.After.Time <= RecentTransitionSeconds && now - c.LastRead <= 3 && c.RecentChanges(now) <= 6
                && Numbers.Plausible(change.Before.Number) && Numbers.Plausible(change.After.Number)
                && (increased ? change.After.Number > change.Before.Number : change.After.Number < change.Before.Number)).ToArray();
            if (matches.Length == 0)
            {
                status = keepWatching ? "没有新的可靠方向线索；已保留候选。"
                    : "没有新的可靠方向线索；已保留候选并继续观察，当前覆盖可能尚未采到属性";
                return (candidates.Count, false);
            }

            if (keepWatching)
            {
                foreach (var candidate in candidates.Values)
                    candidate.DirectionObservedChange = null;
            }
            else
            {
                discoveryOpen = false;
                var keep = matches.Select(c => c.Id).ToHashSet();
                foreach (var candidate in candidates.Values.Where(c => !c.Confirmed && !keep.Contains(c.Id)).ToArray())
                    candidates.Remove(candidate.Id);
            }

            foreach (var candidate in matches)
            {
                candidate.EventMatches++;
                candidate.DirectionObservedChange = candidate.LastChange;
                candidate.LastMarkedChange = candidate.LastChange!.After.Time;
                if (!candidate.Confirmed) candidate.Name = "事件吻合 · 待核对";
                candidate.Evidence = $"用户标记 {eventName}；最近一次{(increased ? "增加" : "减少")}吻合 {candidate.EventMatches} 次；仅方向线索，未识别属性";
            }
            status = keepWatching ? "已标记本轮方向吻合的候选；其它候选仍可复核。"
                : "已关联用户标记；这仍是候选，请核对实际效果";
            return (candidates.Count, true);
        }
    }
    Candidate Get(string id) => candidates.TryGetValue(id, out var c) ? c : throw new InvalidOperationException("候选已不在当前列表，请重新选择。");
    public void Confirm(string id, string name) => Confirm(id, name, null);

    public void Confirm(string id, string name, string? displayedValue)
    {
        lock (gate)
        {
            var c = Get(id);
            if (c.RequiresReconfirmation)
            {
                if (!running || exactSearching)
                    throw new InvalidOperationException("请等当前查找完成后重新确认。");
                var bytes = new byte[Numbers.Size(c.Kind)];
                if (!TryResolveCandidateAddress(c, out ulong confirmAddr) || !memory.Read(confirmAddr, bytes, bytes.Length))
                {
                    InvalidateCandidateRead(c);
                    throw new InvalidOperationException("当前字段读取未恢复，请等取得新读数再确认。");
                }
                Observe(c, bytes, clock.Elapsed.TotalSeconds);
                if (displayedValue != null && Numbers.Format(c.LastBytes, c.Kind) != displayedValue)
                    throw new InvalidOperationException("实读值已变化，请核对当前显示后重新确认。");
                c.RequiresReconfirmation = false;
                c.Evidence = "已重新确认当前读数。应用后还需验证实际效果。";
            }
            else if (c.Invalid)
                throw new InvalidOperationException("当前字段读取未恢复，请等取得新读数再确认。");
            c.Name = string.IsNullOrWhiteSpace(name) ? "已命名属性" : name.Trim();
            ConfirmCandidate(c);
        }
    }
    void ConfirmCandidate(Candidate candidate)
    {
        candidate.Confirmed = true;
        if (candidate.ReadGeneration == 0) candidate.ReadGeneration = ++confirmedBindingSequence;
    }

    static string? ConfirmedStorageBinding(Candidate candidate) => candidate.ReadGeneration > 0
        ? "numeric-read:" + candidate.ReadGeneration.ToString(CultureInfo.InvariantCulture) : null;

    public void Reject(string id) { lock(gate) { discoveryOpen=false; var c=Get(id); c.LockedBytes=null; candidates.Remove(id); } }
    void ClearUnconfirmedCandidates()
    {
        foreach (var id in candidates.Where(pair => !pair.Value.Confirmed).Select(pair => pair.Key).ToArray())
            candidates.Remove(id);
    }
    bool TryResolveCandidateAddress(Candidate candidate, out ulong address)
    {
        if (candidate.DynamicResolver is { } resolver)
            return resolver.TryResolve(memory, out address) &&
                (!candidate.QuickPinBound || (memory.IsAlive && address == candidate.Address));
        address = candidate.Address;
        return !candidate.QuickPinBound;
    }

    public bool TryGetCandidateTarget(string id, out ulong address, out NumberKind kind, out string name)
    {
        address = 0;
        kind = NumberKind.Int32;
        name = "";
        if (string.IsNullOrWhiteSpace(id)) return false;
        lock (gate)
        {
            if (!candidates.TryGetValue(id, out var candidate) || candidate.Invalid)
                return false;
            if (!TryResolveCandidateAddress(candidate, out address) || address < 0x10000UL)
                return false;
            kind = candidate.Kind;
            name = candidate.Name;
            return true;
        }
    }

    bool HasFreshRead(Candidate candidate, double now) =>
        !candidate.Invalid && candidate.LastRead >= trackingStarted && now - candidate.LastRead <= 3;

    void EnsureNoOverlappingLock(Candidate candidate, ulong? targetAddress = null)
    {
        ulong width = (ulong)Numbers.Size(candidate.Kind);
        ulong candidateAddr = targetAddress ?? (TryResolveCandidateAddress(candidate, out ulong resolved) ? resolved : candidate.Address);
        foreach (var other in candidates.Values)
        {
            if (other == candidate || other.LockedBytes is not { } locked) continue;
            if (!TryResolveCandidateAddress(other, out ulong otherAddr)) continue;
            bool overlaps = otherAddr <= candidateAddr
                ? candidateAddr - otherAddr < (ulong)locked.Length
                : otherAddr - candidateAddr < width;
            if (overlaps)
                throw new InvalidOperationException($"此项的存储范围与已锁定字段「{other.Name}」重叠，请先解除该锁定。");
        }
        // Also evict any overlapping bisect-frozen entries so bisect freeze never fights an explicit lock every 10ms.
        if (bisectFrozenBytes.Count > 0)
        {
            List<string>? overlappingFrozen = null;
            foreach (var (frozenId, frozenEntry) in bisectFrozenBytes)
            {
                if (!candidates.TryGetValue(frozenId, out var frozenCand)) continue;
                ulong frozenAddr = frozenEntry.FrozenAddress;
                bool overlaps = frozenAddr <= candidateAddr
                    ? candidateAddr - frozenAddr < (ulong)frozenEntry.Bytes.Length
                    : frozenAddr - candidateAddr < width;
                if (overlaps)
                    (overlappingFrozen ??= []).Add(frozenId);
            }
            if (overlappingFrozen != null)
                foreach (string fid in overlappingFrozen) bisectFrozenBytes.Remove(fid);
        }
    }

    public (bool Ready, IReadOnlyList<ConfirmedNumber> Fields) ReadConfirmedNumbers()
    {
        lock (gate)
        {
            bool ready = NumericReadsReady;
            var now = clock.Elapsed.TotalSeconds;
            var fields = candidates.Values.Where(candidate => candidate.Confirmed).Select(candidate =>
            {
                if (ready && candidate.DynamicResolver != null)
                {
                    if (TryResolveCandidateAddress(candidate, out ulong liveAddr))
                    {
                        var liveBuf = new byte[Numbers.Size(candidate.Kind)];
                        if (memory.Read(liveAddr, liveBuf, liveBuf.Length))
                        {
                            candidate.DynamicUnavailable = false;
                            Observe(candidate, liveBuf, now);
                        }
                        else
                        {
                            candidate.DynamicUnavailable = true;
                        }
                    }
                    else
                    {
                        candidate.DynamicUnavailable = true;
                    }
                }
                bool live = ready && !candidate.DynamicUnavailable && HasFreshRead(candidate, now);
                string? lockedDisplay = (live || (ready && candidate.DynamicUnavailable)) && candidate.LockedBytes is { } target
                    ? Numbers.Format(target, candidate.Kind)
                    : null;
                return new ConfirmedNumber(candidate.Id, candidate.Name, candidate.Kind,
                    live ? Numbers.Format(candidate.LastBytes, candidate.Kind) : "—", candidate.Evidence,
                    live && !candidate.RequiresReconfirmation, live && candidate.TrialWritten && !candidate.Verified, live && candidate.Verified,
                    lockedDisplay)
                {
                    StorageBinding = ConfirmedStorageBinding(candidate),
                    AdaptivePromoted = candidate.AdaptivePromoted,
                    EditScale = candidate.EditScale
                };
            }).ToArray();
            return (ready, fields);
        }
    }
    public void WriteValue(string id, string value, string? displayedValue = null)
    {
        lock (gate)
        {
            var candidate = Get(id);
            if (!candidate.Confirmed)
                throw new InvalidOperationException("请先确认数值。");
            WriteObservedValue(candidate, value, displayedValue);
        }
    }
    public void WriteValue(string id, string value, string? displayedValue, string expectedStorageBinding)
    {
        ArgumentException.ThrowIfNullOrEmpty(displayedValue);
        lock (gate)
        {
            var candidate = RequireStorageBinding(id, expectedStorageBinding);
            RequireReadyBoundAction(candidate);
            WriteObservedValue(candidate, value, displayedValue);
        }
    }

    Candidate RequireStorageBinding(string id, string expectedStorageBinding)
    {
        ArgumentException.ThrowIfNullOrEmpty(expectedStorageBinding);
        var candidate = Get(id);
        if (!candidate.Confirmed || ConfirmedStorageBinding(candidate) != expectedStorageBinding)
            throw new InvalidOperationException("数值绑定已失效，请重新核对当前本局存储。");
        return candidate;
    }

    void RequireReadyBoundAction(Candidate candidate)
    {
        if (candidate.LockedBytes != null)
            throw new InvalidOperationException("此字段已有锁定，请先解除锁定。");
        if (!NumericReadsReady || candidate.RequiresReconfirmation || !HasFreshRead(candidate, clock.Elapsed.TotalSeconds))
            throw new InvalidOperationException("请保持观察运行，核对并确认当前实读。");
    }

    void WriteObservedValue(Candidate candidate, string value, string? displayedValue)
    {
        EnsureWritePermittedLocked();
        if (candidate.RequiresReconfirmation)
            throw new InvalidOperationException("字段读取曾中断，请核对新读数并重新确认后再应用。");
        if (!running || !HasFreshRead(candidate, clock.Elapsed.TotalSeconds))
            throw new InvalidOperationException("请开始观察并等待新采样后再应用。");
        if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
        {
            candidate.DynamicUnavailable = true;
            throw new InvalidOperationException("当前装备或槽位暂无有效目标（例如切到了近战/空槽位）；没有写入。");
        }
        candidate.DynamicUnavailable = false;
        if (displayedValue != null && Numbers.Format(candidate.LastBytes, candidate.Kind) != displayedValue)
            throw new InvalidOperationException("实读值已变化，请核对新值后再应用。");
        EnsureNoOverlappingLock(candidate, liveAddress);
        var target = Numbers.Encode(value, candidate.Kind);
        var readback = new byte[target.Length];
        if (!memory.Read(liveAddress, readback, readback.Length))
        {
            if (candidate.DynamicResolver != null)
            {
                candidate.DynamicUnavailable = true;
                throw new InvalidOperationException("当前装备目标不可读；没有写入。");
            }
            InvalidateCandidateRead(candidate);
            throw new InvalidOperationException("当前读数不可用。请等读数恢复后重新确认。");
        }
        if (!readback.AsSpan().SequenceEqual(candidate.LastBytes))
            throw new InvalidOperationException("数值已变化，请等待下一次刷新后重试。");
        var priorBytes = readback.ToArray();

        if (!memory.Write(liveAddress, target))
            throw new InvalidOperationException("写入失败；可能需要以管理员身份重新运行工具。");
        candidate.LockedBytes = null;
        if (!candidate.AdaptivePromoted)
            candidate.Verified = candidate.TrialWritten = false;
        int mirrorsWritten = SyncMirrorAddressesLocked(candidate, liveAddress, priorBytes, target, isLockPulse: false);
        if (!memory.Read(liveAddress, readback, readback.Length))
        {
            InvalidateCandidateRead(candidate);
            candidate.Evidence = "已发出写入，回读失败。请重新核对和确认。";
            throw new InvalidOperationException(candidate.Evidence);
        }
        if (mirrorsWritten > 0 && !readback.AsSpan().SequenceEqual(target))
        {
            // If an authoritative mirror ticked onto liveAddress in the microsecond before
            // SyncMirrorAddressesLocked finished updating mirrors, re-assert liveAddress now that mirrors hold target.
            if (memory.Write(liveAddress, target))
                memory.Read(liveAddress, readback, readback.Length);
        }
        if (!readback.AsSpan().SequenceEqual(target))
            throw new InvalidOperationException("写入后回读不一致；游戏可能立即覆盖了该值。");
        Observe(candidate, readback, clock.Elapsed.TotalSeconds);
        candidate.TrialWritten = true;
        if (candidate.AdaptivePromoted)
        {
            candidate.Verified = true;
            candidate.Evidence = mirrorsWritten > 0
                ? $"已同步写入主址与 {mirrorsWritten} 处并行缓冲镜像并回读一致；可直接开启锁定"
                : "写入与回读一致；可直接开启锁定";
        }
        else
        {
            candidate.Evidence = "写入与回读一致；请在游戏中确认实际效果";
        }
    }

    int SyncMirrorAddressesLocked(Candidate candidate, ulong primaryAddress, ReadOnlySpan<byte> priorPrimaryBytes, byte[] target, bool isLockPulse)
    {
        var mirrors = candidate.MirrorAddresses;
        if (mirrors is null or { Length: 0 } || !memory.IsAlive) return 0;
        var probe = new byte[target.Length];
        int writtenCount = 0;
        double priorVal = priorPrimaryBytes.Length == target.Length ? Numbers.Decode(priorPrimaryBytes, candidate.Kind) : double.NaN;
        for (int i = 0; i < mirrors.Length; i++)
        {
            ulong mAddr = mirrors[i];
            if (mAddr == 0 || mAddr == primaryAddress) continue;
            if (!memory.Read(mAddr, probe, probe.Length)) continue;
            if (probe.AsSpan().SequenceEqual(target)) continue;
            if (!isLockPulse)
            {
                // Safety guard on explicit one-shot Apply: only sync live mirrors that match the prior value
                // or (for floats/ints with 1-tick skew across double/triple buffers) hold a sane finite value of the same sign.
                bool exactPrior = priorPrimaryBytes.Length == probe.Length && probe.AsSpan().SequenceEqual(priorPrimaryBytes);
                if (!exactPrior)
                {
                    double mVal = Numbers.Decode(probe, candidate.Kind);
                    if (!double.IsFinite(mVal) || !double.IsFinite(priorVal)) continue;
                    double bound = Math.Max(Math.Abs(priorVal) * 4.0, 10000.0);
                    if (Math.Abs(mVal - priorVal) > bound) continue;
                }
            }
            if (memory.Write(mAddr, target))
                writtenCount++;
        }
        return writtenCount;
    }
    /// <summary>
    /// Direct CE-style explicit manual write: reads live pre-write value for audit, writes target immediately
    /// without rejecting normal in-game tick drift or requiring prior Confirm/Verify clicks, and reports honest readback.
    /// Does not forge Verified export status.
    /// </summary>
    public DirectWriteResult WriteManualDirect(string id, string value)
    {
        lock (gate)
        {
            EnsureWritePermittedLocked();
            var candidate = Get(id);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，未执行写入。");
            if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
            {
                candidate.DynamicUnavailable = true;
                throw new InvalidOperationException("当前目标地址暂不可用，未执行写入。");
            }
            candidate.DynamicUnavailable = false;
            var target = Numbers.Encode(value, candidate.Kind);
            EnsureNoOverlappingLock(candidate, liveAddress);
            var priorBytes = new byte[target.Length];
            if (!memory.Read(liveAddress, priorBytes, priorBytes.Length))
            {
                if (candidate.DynamicResolver != null)
                {
                    candidate.DynamicUnavailable = true;
                    throw new InvalidOperationException("当前目标不可读；未执行写入。");
                }
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("目标地址当前不可读，未执行写入。");
            }
            if (!candidate.Confirmed)
                ConfirmCandidate(candidate);
            string priorText = Numbers.Format(priorBytes, candidate.Kind);
            if (!memory.Write(liveAddress, target))
                throw new InvalidOperationException("写入失败；可能需要以管理员身份重新运行工具。");

            int mirrorsWritten = SyncMirrorAddressesLocked(candidate, liveAddress, priorBytes, target, isLockPulse: false);
            var readback = new byte[target.Length];
            if (!memory.Read(liveAddress, readback, readback.Length))
            {
                InvalidateCandidateRead(candidate);
                candidate.Evidence = "已发出写入，回读失败。";
                throw new InvalidOperationException(candidate.Evidence);
            }
            if (mirrorsWritten > 0 && !readback.AsSpan().SequenceEqual(target))
            {
                if (memory.Write(liveAddress, target))
                    memory.Read(liveAddress, readback, readback.Length);
            }
            Observe(candidate, readback, clock.Elapsed.TotalSeconds);
            bool matched = readback.AsSpan().SequenceEqual(target);
            if (candidate.LockedBytes != null)
                candidate.LockedBytes = target;
            candidate.TrialWritten = true;
            string targetText = Numbers.Format(target, candidate.Kind);
            string readbackText = Numbers.Format(readback, candidate.Kind);
            candidate.Evidence = matched
                ? (mirrorsWritten > 0 ? $"已写入 {targetText}（同步 {mirrorsWritten} 处镜像，回读一致）" : $"已写入 {targetText}（回读一致）")
                : $"已写入 {targetText}，当前回读为 {readbackText}（游戏可能动态覆盖，可尝试直接锁定）";
            return new DirectWriteResult(priorText, targetText, readbackText, matched);
        }
    }

    /// <summary>
    /// Direct CE-style explicit manual freeze/unfreeze: immediately toggles lock without requiring prior Apply or Verify.
    /// When targetValue is null/whitespace, freezes the live value currently in memory (just like CE Space key).
    /// </summary>
    public bool ToggleManualDirectLock(string id, string? targetValue = null, ScalarLockMode mode = ScalarLockMode.Fixed)
    {
        lock (gate)
        {
            var candidate = Get(id);
            if (candidate.LockedBytes != null)
            {
                candidate.LockedBytes = null;
                return false;
            }
            EnsureWritePermittedLocked();
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法锁定。");
            if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
            {
                candidate.DynamicUnavailable = true;
                throw new InvalidOperationException("当前目标地址暂不可用，无法锁定。");
            }
            candidate.DynamicUnavailable = false;
            EnsureNoOverlappingLock(candidate, liveAddress);
            int lockLimit = Math.Max(128, options.MaxTracked);
            if (candidates.Values.Count(field => field.LockedBytes != null) >= lockLimit)
                throw new InvalidOperationException($"当前最多同时锁定 {lockLimit} 项。");

            int size = Numbers.Size(candidate.Kind);
            var liveBytes = new byte[size];
            if (!memory.Read(liveAddress, liveBytes, size))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("锁定前无法读取目标地址。");
            }
            byte[] target = string.IsNullOrWhiteSpace(targetValue)
                ? liveBytes.ToArray()
                : Numbers.Encode(targetValue, candidate.Kind);
            if (!candidate.Confirmed)
                ConfirmCandidate(candidate);
            if (!target.AsSpan().SequenceEqual(liveBytes))
            {
                if (!memory.Write(liveAddress, target))
                    throw new InvalidOperationException("锁定写入失败；可能需要以管理员身份重新运行工具。");
                int mirrors = SyncMirrorAddressesLocked(candidate, liveAddress, liveBytes, target, isLockPulse: false);
                var verify = new byte[size];
                if (memory.Read(liveAddress, verify, size))
                {
                    if (mirrors > 0 && !verify.AsSpan().SequenceEqual(target) && memory.Write(liveAddress, target))
                        memory.Read(liveAddress, verify, size);
                    Observe(candidate, verify, clock.Elapsed.TotalSeconds);
                }
            }
            else
            {
                Observe(candidate, liveBytes, clock.Elapsed.TotalSeconds);
                SyncMirrorAddressesLocked(candidate, liveAddress, liveBytes, target, isLockPulse: true);
            }
            candidate.LockMode = mode;
            candidate.LockedBytes = target;
            candidate.TrialWritten = true;
            candidate.Evidence = $"已直接锁定目标 {Numbers.Format(target, candidate.Kind)}（高频 2ms 保活）";
            EnsureLockWorkerRunningLocked();
            return true;
        }
    }

    /// <summary>
    /// Reinterprets a manual address-table candidate at the same live address under a new NumberKind (CE Change Type).
    /// </summary>
    public string ChangeCandidateKind(string id, NumberKind newKind)
    {
        lock (gate)
        {
            var old = Get(id);
            if (old.Kind == newKind) return id;
            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出。");
            ulong addr = TryResolveCandidateAddress(old, out ulong live) ? live : old.Address;
            string newId = Key(addr, newKind);
            int size = Numbers.Size(newKind);
            var buf = new byte[size];
            if (!memory.Read(addr, buf, size))
                throw new InvalidOperationException($"地址 0x{addr:X} 无法按 {newKind} 读取。");
            if (!candidates.TryGetValue(newId, out var created))
            {
                created = new Candidate
                {
                    Id = newId,
                    Address = old.Address,
                    Kind = newKind,
                    Name = old.Name,
                    Evidence = $"已切换类型为 {newKind}",
                    DynamicResolver = old.DynamicResolver,
                    EditScale = old.EditScale
                };
                candidates.Add(newId, created);
            }
            old.LockedBytes = null;
            ConfirmCandidate(created);
            Observe(created, buf, clock.Elapsed.TotalSeconds);
            exactDisplayedIds?.Add(newId);
            return newId;
        }
    }

    public void Verify(string id) { lock(gate) { var c=Get(id); if(!running || !HasFreshRead(c, clock.Elapsed.TotalSeconds) || !c.TrialWritten) throw new InvalidOperationException("请先应用并检查实际效果，保持观察运行。"); c.Verified=true; } }
    public void ToggleLock(string id, string value) => ToggleLock(id, value, ScalarLockMode.Fixed);

    public void ToggleLock(string id, string value, ScalarLockMode mode)
    {
        lock (gate)
        {
            var c = Get(id);
            if (c.LockedBytes != null) { c.LockedBytes = null; return; }
            c.LockMode = mode;
            EnableLock(c, value);
        }
    }

    public void SetLockMode(string id, ScalarLockMode mode)
    {
        lock (gate)
        {
            Get(id).LockMode = mode;
        }
    }

    public ScalarLockMode GetLockMode(string id)
    {
        lock (gate)
        {
            return candidates.TryGetValue(id, out var c) ? c.LockMode : ScalarLockMode.Fixed;
        }
    }

    public void ToggleLock(string id, string value, string expectedStorageBinding)
    {
        lock (gate)
        {
            var candidate = RequireStorageBinding(id, expectedStorageBinding);
            RequireReadyBoundAction(candidate);
            EnableLock(candidate, value);
        }
    }

    void EnableLock(Candidate candidate, string value)
    {
        EnsureWritePermittedLocked();
        if (!running || !candidate.Verified || !HasFreshRead(candidate, clock.Elapsed.TotalSeconds))
            throw new InvalidOperationException("请先应用、确认实际效果，并保持观察运行。");
        if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
        {
            candidate.DynamicUnavailable = true;
            throw new InvalidOperationException("当前装备或槽位暂无有效目标（例如切到了近战/空槽位），暂不可锁定。");
        }
        candidate.DynamicUnavailable = false;
        EnsureNoOverlappingLock(candidate, liveAddress);
        int lockLimit = Math.Min(16, options.MaxTracked);
        if (candidates.Values.Count(field => field.LockedBytes != null) >= lockLimit)
            throw new InvalidOperationException($"当前刷新预算最多同时锁定 {lockLimit} 项。");
        var target = Numbers.Encode(value, candidate.Kind);
        if (!target.AsSpan().SequenceEqual(candidate.LastBytes))
        {
            if (!candidate.AdaptivePromoted)
                throw new InvalidOperationException("请先把目标值应用并验证，再锁定该值。");
            var preRead = new byte[target.Length];
            if (!memory.Read(liveAddress, preRead, preRead.Length))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("锁定前无法读取字段，未执行写入。");
            }
            if (!preRead.AsSpan().SequenceEqual(candidate.LastBytes))
                throw new InvalidOperationException("锁定前实读值已变化，请核对新值后再锁定。");
            // Adaptive official/save/HUD attributes support explicit one-step write + lock without a separate trial gate.
            if (!memory.Write(liveAddress, target))
                throw new InvalidOperationException("锁定前写入目标值失败。请确认进程权限和目标仍存在。");
            int lockMirrors = SyncMirrorAddressesLocked(candidate, liveAddress, preRead, target, isLockPulse: false);
            var verifyRead = new byte[target.Length];
            if (!memory.Read(liveAddress, verifyRead, verifyRead.Length))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("锁定前写入已发出但回读失败，请重新核对。");
            }
            if (lockMirrors > 0 && !verifyRead.AsSpan().SequenceEqual(target))
            {
                if (memory.Write(liveAddress, target))
                    memory.Read(liveAddress, verifyRead, verifyRead.Length);
            }
            if (!verifyRead.AsSpan().SequenceEqual(target))
                throw new InvalidOperationException("写入后回读不一致；游戏可能立即覆盖了该值。");
            Observe(candidate, verifyRead, clock.Elapsed.TotalSeconds);
            candidate.LockedBytes = target;
            return;
        }
        var current = new byte[target.Length];
        if (!memory.Read(liveAddress, current, current.Length))
        {
            if (candidate.DynamicResolver != null)
            {
                candidate.DynamicUnavailable = true;
                throw new InvalidOperationException("当前装备目标不可读，暂不可锁定。");
            }
            InvalidateCandidateRead(candidate);
            throw new InvalidOperationException("锁定前无法读取字段。请等读数恢复后重新确认。");
        }
        if (!current.AsSpan().SequenceEqual(target))
            throw new InvalidOperationException("实读值已变化，请核对新值后再锁定。");
        SyncMirrorAddressesLocked(candidate, liveAddress, current, target, isLockPulse: true);
        candidate.LockedBytes = target;
    }

    public void Unlock(string? id = null)
    {
        lock (gate)
        {
            if (id != null)
            {
                bisectFrozenBytes.Remove(id);
                if (candidates.TryGetValue(id, out var candidate))
                    candidate.LockedBytes = null;
                return;
            }
            bisectFrozenBytes.Clear();
            foreach (var candidate in candidates.Values)
                candidate.LockedBytes = null;
        }
    }

    public int BisectFrozenCount { get { lock (gate) return bisectFrozenBytes.Count; } }

    /// <summary>
    /// Explicitly freezes a temporary batch (up to 64) of scan candidates at their current live bytes
    /// for binary-search isolation without altering regular lock or Verified states.
    /// </summary>
    public int SetBisectFreeze(IReadOnlyCollection<string> candidateIds)
    {
        ArgumentNullException.ThrowIfNull(candidateIds);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            bisectFrozenBytes.Clear();
            if (candidateIds.Count == 0)
                return 0;
            EnsureWritePermittedLocked();
            if (!running || !memory.IsAlive)
                throw new InvalidOperationException("请先保持观察运行，再执行二分试冻排查。");

            var claimedSpans = new List<(ulong Start, ulong End)>();
            foreach (var existing in candidates.Values)
            {
                if (existing.LockedBytes is null) continue;
                if (TryResolveCandidateAddress(existing, out ulong addr))
                    claimedSpans.Add((addr, addr + (ulong)Numbers.Size(existing.Kind)));
            }

            int frozen = 0;
            foreach (string id in candidateIds)
            {
                if (frozen >= BinaryFreezeSession.MaxBatchSize) break;
                if (string.IsNullOrWhiteSpace(id) || bisectFrozenBytes.ContainsKey(id)) continue;
                if (!candidates.TryGetValue(id, out var candidate) || candidate.Invalid || candidate.LockedBytes != null) continue;
                if (!TryResolveCandidateAddress(candidate, out ulong liveAddress)) continue;

                int size = Numbers.Size(candidate.Kind);
                ulong end = liveAddress + (ulong)size;
                if (claimedSpans.Any(span => liveAddress < span.End && span.Start < end))
                    continue;

                var snapshot = new byte[size];
                if (!memory.Read(liveAddress, snapshot, size))
                    continue;

                bisectFrozenBytes[id] = (liveAddress, snapshot);
                claimedSpans.Add((liveAddress, end));
                frozen++;
            }
            return frozen;
        }
    }

    public void ClearBisectFreeze()
    {
        lock (gate)
            bisectFrozenBytes.Clear();
    }

    /// <summary>
    /// Explicit reversible probe write on a fresh candidate: reads current live value, writes a tiny probe target,
    /// verifies readback, and returns exact before/after values so the user can revert in one click.
    /// Does not mark the candidate as Verified.
    /// </summary>
    public ProbeWriteOutcome ProbeWriteCandidate(string id, string probeValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(probeValue);
        lock (gate)
        {
            EnsureWritePermittedLocked();
            var candidate = Get(id);
            if (!running || !memory.IsAlive || !HasFreshRead(candidate, clock.Elapsed.TotalSeconds))
                throw new InvalidOperationException("请保持观察运行并等待最新读数后，再进行试写验证。");
            if (candidate.LockedBytes != null)
                throw new InvalidOperationException("该候选当前处于锁定状态，请先解除锁定再试写验证。");
            if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
                throw new InvalidOperationException("当前候选地址暂不可用，未执行试写。");
            EnsureNoOverlappingLock(candidate, liveAddress);

            bisectFrozenBytes.Remove(id);
            int size = Numbers.Size(candidate.Kind);
            var beforeBytes = new byte[size];
            if (!memory.Read(liveAddress, beforeBytes, size))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("试写前读取原值失败，未执行写入。");
            }
            if (!beforeBytes.AsSpan().SequenceEqual(candidate.LastBytes))
                throw new InvalidOperationException("试写前实读值已变化，请核对新值后再试写。");
            string beforeDisplay = Numbers.Format(beforeBytes, candidate.Kind);

            var targetBytes = Numbers.Encode(probeValue, candidate.Kind);
            if (!memory.Write(liveAddress, targetBytes))
                throw new InvalidOperationException("试写失败；请确认进程仍在运行且具备写入权限。");

            var afterBytes = new byte[size];
            if (!memory.Read(liveAddress, afterBytes, size))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("试写已发出但回读失败，请立即确认游戏状态。");
            }

            Observe(candidate, afterBytes, clock.Elapsed.TotalSeconds);
            string afterDisplay = Numbers.Format(afterBytes, candidate.Kind);
            bool accepted = afterBytes.AsSpan().SequenceEqual(targetBytes);
            string summary = accepted
                ? $"试写生效：原值 {beforeDisplay} → {afterDisplay}（存储回读一致；可点击「撤回原值」无损恢复）"
                : $"试写后回读为 {afterDisplay}（目标 {probeValue}，原值 {beforeDisplay}；游戏可能立即回弹或改写该值）";
            return new ProbeWriteOutcome(id, beforeDisplay, probeValue, afterDisplay, accepted, summary);
        }
    }

    public ProbeWriteOutcome RevertCandidateProbe(string id, string originalValue)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(originalValue);
        lock (gate)
        {
            EnsureWritePermittedLocked();
            var candidate = Get(id);
            if (!running || !memory.IsAlive || candidate.Invalid)
                throw new InvalidOperationException("观察已停止、目标已失效或进程已退出，无法撤回原值。");
            if (candidate.LockedBytes != null)
                throw new InvalidOperationException("该候选当前处于锁定状态，请先解除锁定再撤回原值。");
            if (!TryResolveCandidateAddress(candidate, out ulong liveAddress))
                throw new InvalidOperationException("目标地址已失效，无法撤回原值。");
            EnsureNoOverlappingLock(candidate, liveAddress);

            bisectFrozenBytes.Remove(id);
            int size = Numbers.Size(candidate.Kind);
            var currentBytes = new byte[size];
            if (!memory.Read(liveAddress, currentBytes, size))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("撤回前目标地址不可读，未执行写入。");
            }
            string currentDisplay = Numbers.Format(currentBytes, candidate.Kind);

            var origBytes = Numbers.Encode(originalValue, candidate.Kind);
            if (!memory.Write(liveAddress, origBytes))
                throw new InvalidOperationException("撤回原值失败；请检查目标进程状态。");

            var afterBytes = new byte[size];
            if (!memory.Read(liveAddress, afterBytes, size))
            {
                InvalidateCandidateRead(candidate);
                throw new InvalidOperationException("撤回已发出但回读失败。");
            }

            Observe(candidate, afterBytes, clock.Elapsed.TotalSeconds);
            string afterDisplay = Numbers.Format(afterBytes, candidate.Kind);
            bool accepted = afterBytes.AsSpan().SequenceEqual(origBytes);
            string summary = accepted
                ? $"已无损还原为原值 {afterDisplay}（回读一致）"
                : $"已写回原值 {originalValue}，当前回读 {afterDisplay}";
            return new ProbeWriteOutcome(id, currentDisplay, originalValue, afterDisplay, accepted, summary);
        }
    }
    public void Unlock(string id, string expectedStorageBinding)
    {
        lock (gate)
            RequireStorageBinding(id, expectedStorageBinding).LockedBytes = null;
    }

    public List<ProfileEntry> ExportEntries()
    {
        (string Name, NumberKind Kind, ulong Address)[] entries;
        lock (gate)
            entries = candidates.Values.Where(c => c.Verified)
                .Select(c => (c.Name, c.Kind, TryResolveCandidateAddress(c, out ulong live) ? live : c.Address))
                .ToArray();

        var hash = Profiles.CreateHashLookup();
        return entries.Select(entry => Profiles.CreateEntry(memory, entry.Name, entry.Kind, entry.Address, hash)).ToList();
    }
    public void ImportEntry(ProfileEntry entry) => ImportEntries([entry]);
    public void ImportEntries(IReadOnlyList<ProfileEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        if (entries.Count == 0) return;
        if (entries.Count > options.MaxCandidates) throw new InvalidOperationException("导入后候选将超过上限。");

        // Locator validation can hash module files. Keep it outside the scanner's lock.
        var hash = Profiles.CreateHashLookup();
        var staged = new Dictionary<string, Candidate>(entries.Count);
        foreach (var entry in entries)
        {
            if (entry is null) throw new InvalidDataException("空条目。");
            var address = Profiles.Resolve(memory, entry, hash);
            var key = Key(address, entry.Kind);
            var candidate = new Candidate
            {
                Id = key, Address = address, Kind = entry.Kind, Name = entry.Name,
                Confirmed = true, Evidence = "导入定位成功，实际效果需重新验证"
            };
            if (!staged.TryAdd(key, candidate))
                throw new InvalidDataException("方案中有条目指向相同地址和数据类型。");
        }
        lock (gate)
        {
            int additions = staged.Keys.Count(key => !candidates.ContainsKey(key));
            if (additions > options.MaxCandidates - candidates.Count)
                throw new InvalidOperationException("导入后候选将超过上限。");
            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出，未导入方案。");

            foreach (var candidate in staged.Values)
            {
                var bytes = new byte[Numbers.Size(candidate.Kind)];
                if (!memory.Read(candidate.Address, bytes, bytes.Length))
                    throw new InvalidOperationException($"导入目标「{candidate.Name}」不可读。");
                Observe(candidate, bytes, clock.Elapsed.TotalSeconds);
            }
            if (!memory.IsAlive) throw new InvalidOperationException("游戏进程已退出，未导入方案。");

            // Finish preparing storage before replacing any live row, including rows with active locks.
            candidates.EnsureCapacity(candidates.Count + additions);
            foreach (var (key, candidate) in staged)
            {
                ConfirmCandidate(candidate);
                candidates[key] = candidate;
            }
        }
    }

    /// <summary>
    /// Resolves a confirmed or exact candidate and performs bounded read-only neighborhood clustering
    /// and 1-level static module pointer backtracing without writing target memory.
    /// </summary>
    public NativeCandidateStructure AnalyzeNativeCandidate(
        string fieldId,
        int beforeBytes = 64,
        int afterBytes = 256,
        int maxStructOffset = 0x400,
        int maxLeads = 16,
        int maxReadBytes = 8 * 1024 * 1024)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fieldId);
        ulong address;
        NumberKind kind;
        string name;
        string id;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var candidate = Get(fieldId);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法分析候选结构。");
            if (candidate.Invalid)
                throw new InvalidOperationException("当前字段读取未恢复，请等取得新读数后再分析。");
            address = TryResolveCandidateAddress(candidate, out ulong liveAddr) ? liveAddr : candidate.Address;
            kind = candidate.Kind;
            name = candidate.Name;
            id = candidate.Id;
        }

        return NativeStructureClusterer.AnalyzeCandidate(
            memory, id, name, address, kind,
            beforeBytes, afterBytes, maxStructOffset, maxLeads, maxReadBytes);
    }

    /// <summary>
    /// Reads a bounded neighborhood and 1-level static module pointer leads around a confirmed or exact candidate without writing target memory.
    /// </summary>
    public NativeCandidateStructure InspectConfirmedCandidateStructure(string fieldId, int beforeBytes = 64, int afterBytes = 256)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var candidate = Get(fieldId);
            if (!candidate.Confirmed && exactDisplayedIds?.Contains(candidate.Id) != true)
                throw new InvalidOperationException("请先确认数值，或选中一次精确查找的命中。");
        }
        return AnalyzeNativeCandidate(fieldId, beforeBytes: Math.Clamp(beforeBytes, 0, 2048),
            afterBytes: Math.Clamp(afterBytes, 16, 4096), maxStructOffset: 0x400, maxLeads: 8, maxReadBytes: 4 * 1024 * 1024);
    }

    public NativeObservationSummary InspectConfirmedNeighborhood(string fieldId) =>
        NativeObservationSummary.From(InspectConfirmedCandidateStructure(fieldId));

    /// <summary>
    /// Computes fixed struct stride between two tracked candidates and expands sibling SLG/party units read-only.
    /// </summary>
    public NativeStrideReport AnalyzeStrideFromPair(
        string firstFieldId,
        string secondFieldId,
        int maxUnits = 12,
        IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Label)>? templateSlots = null)
    {
        ulong firstAddr, secondAddr;
        NumberKind kind;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var first = Get(firstFieldId);
            var second = Get(secondFieldId);
            if (first.Kind != second.Kind)
                throw new InvalidOperationException("两位参考单位的字段存储类型不一致，请先统一类型再展开步长阵列。");
            firstAddr = TryResolveCandidateAddress(first, out ulong liveFirst) ? liveFirst : first.Address;
            secondAddr = TryResolveCandidateAddress(second, out ulong liveSecond) ? liveSecond : second.Address;
            kind = first.Kind;
        }
        return NativeArrayStrideAnalyzer.AnalyzePairStride(memory, firstAddr, secondAddr, kind, maxUnits, templateSlots);
    }

    /// <summary>
    /// Attempts bounded read-only auto-detection of a repeating struct stride from one confirmed/exact candidate.
    /// </summary>
    public NativeStrideReport? DetectAutoStride(
        string anchorFieldId,
        int maxUnits = 12,
        IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Label)>? templateSlots = null)
    {
        ulong addr;
        NumberKind kind;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var anchor = Get(anchorFieldId);
            addr = TryResolveCandidateAddress(anchor, out ulong liveAnchor) ? liveAnchor : anchor.Address;
            kind = anchor.Kind;
        }
        return NativeArrayStrideAnalyzer.DetectAutoStride(memory, addr, kind, maxUnits, templateSlots: templateSlots);
    }

    /// <summary>
    /// Runs a bounded read-only multi-value grouped scan (e.g. "817,185,255,645") within a tight memory window.
    /// Zero target memory writes.
    /// </summary>
    public GroupedScanResult ScanGroupedValues(string rawValues, int windowBytes = 256, NumberKind? kind = null,
        IReadOnlyList<MemoryRegion>? scope = null, CancellationToken cancellation = default, bool pruneDominantNoise = true)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法执行多值联合查找。");
        }
        return NativeGroupedScanner.Scan(memory, rawValues, windowBytes, kind, scope: scope, cancellation: cancellation, pruneDominantNoise: pruneDominantNoise);
    }

    public IReadOnlyList<GroupedScanSlot> ExpandGroupedClusterNeighbors(GroupedScanMatch cluster, int leadBytes = 16, int tailBytes = 32, int maxExtraSlots = 12)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法展开同组周边。");
        }
        return NativeGroupedScanner.ExpandClusterNeighbors(memory, cluster, leadBytes, tailBytes, maxExtraSlots);
    }

    public GroupedScanResult ScanGroupedByVftableFingerprint(string moduleName, ulong vftRva, int vftDeltaBytes,
        int spanBytes, NumberKind kind, IReadOnlyList<int> slotOffsets, int minMirrors = 0, int twinOffsetBytes = 0,
        IReadOnlyList<MemoryRegion>? scope = null, CancellationToken cancellation = default, int fixedPointFactor = 1)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法执行结构指纹复现。");
        }
        return NativeGroupedScanner.ScanByVftableFingerprint(memory, moduleName, vftRva, vftDeltaBytes, spanBytes, kind, slotOffsets, minMirrors, twinOffsetBytes, scope: scope, cancellation: cancellation, fixedPointFactor: fixedPointFactor);
    }

    public RatioScanResult ScanRatioBars(double targetRatio, double tolerance = 0.08, IReadOnlyList<MemoryRegion>? scope = null, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法执行血条比例扫描。");
        }
        return NativeSmartLocate.ScanRatioPairs(memory, targetRatio, tolerance, scope: scope, cancellation: cancellation);
    }

    public RatioScanResult NarrowRatioBars(IReadOnlyList<RatioPairMatch> previous, double newRatio, double tolerance = 0.08, CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法执行血条比例复筛。");
        }
        return NativeSmartLocate.NarrowRatioPairs(memory, previous, newRatio, tolerance, cancellation);
    }

    public SelectedPointerStepResult CaptureSelectedPointerStepA(IReadOnlyList<MemoryRegion>? scope = null, CancellationToken cancellation = default)
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); }
        return NativeSmartLocate.CaptureSelectedPointerStepA(memory, scope: scope, cancellation: cancellation);
    }

    public SelectedPointerStepResult FilterSelectedPointerStepB(IReadOnlyList<SelectedPointerSlot> stepA, CancellationToken cancellation = default)
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); }
        return NativeSmartLocate.FilterSelectedPointerStepB(memory, stepA, cancellation);
    }

    public SelectedPointerStepResult FilterSelectedPointerStepBackA(IReadOnlyList<SelectedPointerSlot> stepB, CancellationToken cancellation = default)
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); }
        return NativeSmartLocate.FilterSelectedPointerStepBackA(memory, stepB, cancellation);
    }

    public IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Value)> InspectSelectedObjectScalars(ulong objectBase, int scanBytes = 0x200, int maxSlots = 12)
    {
        lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); }
        return NativeSmartLocate.InspectPointedObjectScalars(memory, objectBase, scanBytes, maxSlots);
    }

    public GroupedScanResult NarrowGroupedValues(
        IReadOnlyList<GroupedScanMatch> previousMatches,
        string rawNewValues,
        int windowBytes = 256,
        NumberKind? kind = null,
        CancellationToken cancellation = default)
    {
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法执行多值二次筛选。");
        }
        return NativeGroupedScanner.NarrowMatches(memory, previousMatches, rawNewValues, windowBytes, kind, cancellation);
    }

    public void RemoveAdaptiveFields(IEnumerable<string> ids)
    {
        if (ids == null) return;
        lock (gate)
        {
            if (disposed) return;
            foreach (string id in ids)
            {
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (candidates.TryGetValue(id, out var existing) && existing.AdaptivePromoted)
                {
                    existing.LockedBytes = null;
                    candidates.Remove(id);
                }
            }
        }
    }

    public bool RenameAdaptiveField(string id, string newName)
    {
        if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(newName)) return false;
        string clean = newName.Trim();
        if (clean.Length > 48) clean = clean[..48];
        lock (gate)
        {
            if (disposed || !candidates.TryGetValue(id, out var existing)) return false;
            existing.Name = clean;
            return true;
        }
    }

    public sealed record HudAdaptiveDiscoveryResult(
        int PromotedCount,
        IReadOnlyList<string> PromotedIds,
        IReadOnlyList<string> PromotedLabels,
        NativeStrideReport? DetectedStride,
        string Summary);

    /// <summary>
    /// Strictly read-only promotion of an adaptively discovered scalar (e.g., via full-window HUD OCR + Quorum GroupedScan
    /// or decompressed save cross-reference) into the confirmed quick-panel attribute list so it can be explicitly written
    /// and locked by the user. Never writes target memory or marks TrialWritten/Verified.
    /// </summary>
    public string PromoteAdaptiveField(ulong address, NumberKind kind, string label, string evidence,
        DynamicAddressResolver? dynamicResolver = null, IReadOnlyList<ulong>? mirrorAddresses = null,
        double editScale = 1.0)
    {
        string id = Key(address, kind);
        var bytes = new byte[Numbers.Size(kind)];
        double cleanScale = double.IsFinite(editScale) && editScale > 0 ? editScale : 1.0;
        ulong[]? cleanMirrors = mirrorAddresses is { Count: > 0 }
            ? mirrorAddresses.Where(a => a != 0 && a != address).Distinct().Take(15).ToArray()
            : null;
        if (cleanMirrors is { Length: 0 }) cleanMirrors = null;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法登记自适应属性。");
            ulong readAddr = dynamicResolver != null && dynamicResolver.TryResolve(memory, out ulong liveAddr)
                ? liveAddr
                : address;
            if (!memory.Read(readAddr, bytes, bytes.Length))
                throw new InvalidOperationException("目标地址当前无法读取。");

            double now = clock.Elapsed.TotalSeconds;
            string cleanLabel = string.IsNullOrWhiteSpace(label) ? "画面推测属性" : label.Trim();
            string cleanEvidence = string.IsNullOrWhiteSpace(evidence)
                ? "画面自适应识别（只读）；应用并核对游戏效果后可锁定。"
                : evidence.Trim();

            if (!candidates.TryGetValue(id, out var candidate))
            {
                candidate = new Candidate
                {
                    Id = id,
                    Address = address,
                    Kind = kind,
                    Name = cleanLabel,
                    Evidence = cleanEvidence,
                    LastBytes = bytes,
                    LastRead = now,
                    NumericPriority = Numbers.PreferredObservationPriority,
                    Confirmed = true,
                    RequiresReconfirmation = false,
                    TrialWritten = true,
                    Verified = true,
                    AdaptivePromoted = true,
                    EditScale = cleanScale,
                    MirrorAddresses = cleanMirrors,
                    DynamicResolver = dynamicResolver,
                    DynamicUnavailable = false
                };
                if (candidates.Count >= options.MaxCandidates)
                {
                    var victim = candidates.Values
                        .Where(c => !c.Confirmed && c.LockedBytes == null)
                        .OrderBy(c => c.NumericPriority)
                        .ThenBy(c => c.LastRead)
                        .FirstOrDefault();
                    if (victim != null) candidates.Remove(victim.Id);
                }
                if (candidates.Count >= options.MaxCandidates)
                    throw new InvalidOperationException("候选观察列表已满。");
                ConfirmCandidate(candidate);
                candidates[id] = candidate;
            }
            else
            {
                if (!candidate.Confirmed || candidate.Name.StartsWith("画面推测", StringComparison.Ordinal)
                    || candidate.Name.StartsWith("邻域", StringComparison.Ordinal)
                    || candidate.Name.StartsWith("数值匹配", StringComparison.Ordinal))
                {
                    candidate.Name = cleanLabel;
                    candidate.Evidence = cleanEvidence;
                }
                ConfirmCandidate(candidate);
                candidate.RequiresReconfirmation = false;
                candidate.TrialWritten = true;
                candidate.Verified = true;
                candidate.AdaptivePromoted = true;
                candidate.EditScale = cleanScale;
                candidate.MirrorAddresses = cleanMirrors;
                if (dynamicResolver != null)
                {
                    candidate.DynamicResolver = dynamicResolver;
                    candidate.DynamicUnavailable = false;
                }
                candidate.NumericPriority = Math.Max(candidate.NumericPriority, Numbers.PreferredObservationPriority);
            }
            Observe(candidate, bytes, now);
            return id;
        }
    }

    static readonly HashSet<string> CurrencyLikeStatusLabels = new(StringComparer.OrdinalIgnoreCase)
    {
        "金錢", "金钱", "金币", "金幣", "所持金", "資金", "资金", "gold", "money", "coins", "score"
    };

    /// <summary>
    /// End-to-end read-only adaptive native discovery driven by full-window HUD status readings:
    /// 1) Runs subset-tolerant Quorum GroupedScan across character stats (tolerating derived stats/globals)
    ///    and promotes unique/dominant struct slots + adjacent cur/max pairs into quick-panel attributes;
    /// 2) Runs unique high-salience scan for standalone large currency/score values (>= 1000);
    /// 3) Checks read-only SLG repeating stride around the struct anchor.
    /// Performs ZERO target memory writes; user must still explicitly click Apply / Verify / Lock.
    /// </summary>
    public HudAdaptiveDiscoveryResult RunHudAdaptiveDiscovery(
        IReadOnlyList<StatusPanelReading> readings,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(readings);
        if (readings.Count == 0)
            return new(0, [], [], null, "未读取到状态面板数值。");

        var promotedIds = new List<string>();
        var promotedLabels = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal);
        NativeStrideReport? strideReport = null;

        // 1. Separate character-struct stats from standalone large currency/global values
        var structCandidates = new List<(string Label, string ValueText, StatusPanelReading Reading)>();
        var standaloneCandidates = new List<(string Label, string ValueText, StatusPanelReading Reading)>();

        foreach (var r in readings)
        {
            if (r.Current != decimal.Truncate(r.Current) && Math.Abs(r.Current) < 1m) continue;
            string valText = r.Current.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);
            bool isCurrency = CurrencyLikeStatusLabels.Contains(r.Label);
            if (isCurrency || Math.Abs(r.Current) >= 100_000m)
            {
                if (Math.Abs(r.Current) >= 1000m)
                    standaloneCandidates.Add((r.Label, valText, r));
            }
            else if (Math.Abs(r.Current) >= 2m && Math.Abs(r.Current) <= 999_999m)
            {
                structCandidates.Add((r.Label, valText, r));
            }
        }

        // Deduplicate by value text while preserving first label
        var uniqueStruct = structCandidates
            .GroupBy(x => x.ValueText, StringComparer.Ordinal)
            .Select(g => g.First())
            .Take(10)
            .ToList();

        if (uniqueStruct.Count >= 3)
        {
            int quorum = Math.Min(3, uniqueStruct.Count);
            var grouped = NativeGroupedScanner.ScanQuorum(
                memory,
                uniqueStruct.Select(x => x.ValueText).ToArray(),
                minMatchedValues: quorum,
                windowBytes: 256,
                maxMatches: 8,
                scope: scope,
                cancellation: cancellation);

            bool strongHit = grouped.Matches.Count == 1
                || (grouped.Matches.Count >= 2 && (
                    grouped.Matches[0].Slots.Count > grouped.Matches[1].Slots.Count
                    || (grouped.Matches[0].Slots.Count >= 4 && grouped.Matches[0].UniformWidth && grouped.Matches[0].SpanBytes <= 128)));

            if (strongHit)
            {
                var best = grouped.Matches[0];
                foreach (var slot in best.Slots)
                {
                    if (slot.QueryIndex < 0 || slot.QueryIndex >= uniqueStruct.Count) continue;
                    var src = uniqueStruct[slot.QueryIndex];
                    string label = $"画面推测：{src.Label}";
                    string ev = $"画面多值联合自动定位（同结构体命中 {best.Slots.Count}/{uniqueStruct.Count} 项，跨度 {best.SpanBytes}B，只读）；点击应用并核对游戏效果后可锁定。";
                    try
                    {
                        string id = PromoteAdaptiveField(slot.Address, slot.Kind, label, ev);
                        if (seenIds.Add(id))
                        {
                            promotedIds.Add(id);
                            promotedLabels.Add($"{src.Label}={slot.Value}");
                        }
                        // If HUD showed cur/max (e.g., 817/817 or 2836/5000), probe immediate +/- width for max value
                        if (src.Reading.Maximum is { } maxVal && maxVal >= 2m && maxVal <= 999_999m)
                        {
                            string maxText = maxVal.ToString("G29", System.Globalization.CultureInfo.InvariantCulture);
                            int w = Numbers.Size(slot.Kind);
                            foreach (long delta in new long[] { w, -w })
                            {
                                if (delta < 0 && slot.Address < (ulong)(-delta)) continue;
                                ulong maxAddr = delta >= 0 ? slot.Address + (ulong)delta : slot.Address - (ulong)(-delta);
                                if (best.Slots.Any(s => s.Address == maxAddr)) continue;
                                var buf = new byte[w];
                                if (memory.Read(maxAddr, buf, w) && Numbers.Format(buf, slot.Kind) == maxText)
                                {
                                    string maxId = PromoteAdaptiveField(maxAddr, slot.Kind, $"画面推测：{src.Label}上限",
                                        $"画面 {src.Reading.Display} 紧邻上限槽位（只读）；应用并核对后可锁定。");
                                    if (seenIds.Add(maxId))
                                    {
                                        promotedIds.Add(maxId);
                                        promotedLabels.Add($"{src.Label}上限={maxText}");
                                    }
                                    break;
                                }
                            }
                        }
                    }
                    catch (InvalidOperationException) { }
                }

                // Read-only SLG repeating stride check from the primary struct slot
                if (best.Slots.Count > 0)
                {
                    var anchorSlot = best.Slots[0];
                    var templates = best.Slots.Skip(1)
                        .Select(s => (s.RelativeOffsetBytes - anchorSlot.RelativeOffsetBytes, s.Kind,
                            s.QueryIndex < uniqueStruct.Count ? uniqueStruct[s.QueryIndex].Label : s.RelativeOffset))
                        .ToArray();
                    strideReport = NativeArrayStrideAnalyzer.DetectAutoStride(
                        memory, anchorSlot.Address, anchorSlot.Kind, maxUnits: 12, minStride: 0x10, maxStride: 0x400,
                        templateSlots: templates);
                }
            }
        }

        // 2. High-salience standalone values (e.g. 金錢 89355299)
        foreach (var item in standaloneCandidates.Take(3))
        {
            cancellation.ThrowIfCancellationRequested();
            var hits = NativeGroupedScanner.ScanUniqueHighValue(memory, item.ValueText, maxHits: 2, scope: scope, cancellation: cancellation);
            if (hits.Count is >= 1 and <= 2)
            {
                // Prefer Int32/Int64 if multiple widths hit
                var chosen = hits.FirstOrDefault(h => h.Kind is NumberKind.Int32 or NumberKind.Int64);
                if (chosen.Address == 0) chosen = hits[0];
                try
                {
                    string label = $"画面推测：{item.Label}";
                    string id = PromoteAdaptiveField(chosen.Address, chosen.Kind, label,
                        $"画面唯一大额数值自动定位（全内存命中 {hits.Count} 处，只读）；点击应用并核对游戏效果后可锁定。");
                    if (seenIds.Add(id))
                    {
                        promotedIds.Add(id);
                        promotedLabels.Add($"{item.Label}={chosen.Value}");
                    }
                }
                catch (InvalidOperationException) { }
            }
        }

        string strideNote = strideReport != null
            ? $" 另检测到 SLG 同构阵列（步长 +0x{strideReport.StrideBytes:X}，{strideReport.Units.Count} 个单位）。"
            : "";
        string summary = promotedIds.Count > 0
            ? $"画面自适应识别 {promotedIds.Count} 项属性（{string.Join("、", promotedLabels.Take(6))}），已直接送入快捷窗「属性」页可写可锁。{strideNote}"
            : "本帧画面数值未能唯一锁定内存结构体；可切换到角色完整属性页再试。";

        return new HudAdaptiveDiscoveryResult(promotedIds.Count, promotedIds, promotedLabels, strideReport, summary);
    }

    /// <summary>
    /// Performs read-only live PE string-xref structural reconstruction on the attached process's main executable
    /// (works directly on unpacked RAM even when the on-disk PE is packed). Zero memory writes.
    /// </summary>
    public NativeCodeStructAnalysis AnalyzeNativeCodeBlueprints(CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return NativeCodeStructAnalyzer.AnalyzeProcess(memory, cancellation: cancellation);
    }

    /// <summary>
    /// Binds recovered native struct blueprints to live process memory using known data-table record fingerprints.
    /// Strictly read-only (zero memory writes).
    /// </summary>
    public IReadOnlyList<BoundBlueprintInstance> BindNativeBlueprints(
        IReadOnlyList<NativeStructBlueprint> blueprints,
        IReadOnlyList<BlueprintRecordFingerprint> records,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        return NativeBlueprintInstanceFinder.BindByRecordFingerprints(memory, blueprints, records, scope, cancellation);
    }

    static int BlueprintCategoryRank(string category) => category switch
    {
        "survival" => 8,
        "economy" => 7,
        "growth" => 6,
        "combat" => 5,
        "movement" => 5,
        "stat" => 4,
        "equipment" => 3,
        _ => 1
    };

    static bool IsInternalEngineBlueprintField(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low is "weaponmodel" or "viewmodel" or "weapons" or "model" or "modelindex" or "colormap"
            or "skin" or "body" or "effects" or "flags" or "spawnflags" or "fixangle" or "movetype"
            or "solid" or "takedamage" or "deadflag" or "framerate" or "pitch_speed" or "yaw_speed"
            or "idealpitch" or "idealyaw" or "sequence" or "gaitsequence" or "impulse" or "button"
            or "oldbuttons" or "waterlevel" or "watertype" or "dmg_take" or "dmg_save" or "dmgtime"
            or "air_finished" or "pain_finished" or "radsuit_finished" or "ltime" or "nextthink"
            or "animtime" or "frame" or "rendermode" or "renderamt" or "renderfx" or "ideal_yaw"
            or "ideal_pitch" or "light_level" or "gamestate" or "groupinfo" or "weaponanim"
            or "binduck" or "fltimesteepsound" or "flswimtime" or "flducktime" or "pushmsec"
            or "controller" or "blending" or "teleport_time" or "noise" or "noise1" or "noise2" or "noise3")
            return true;
        return low.StartsWith("iuser", StringComparison.Ordinal) || low.StartsWith("fuser", StringComparison.Ordinal);
    }

    static int ScorePromotedBlueprintField(BoundBlueprintField f)
    {
        string low = f.FieldName.ToLowerInvariant();
        if (low is "health" or "hp") return 110;
        if (low is "armorvalue" or "armor") return 108;
        if (low is "money" or "gold") return 106;
        if (low is "m_iclip" or "clip") return 104;
        if (low.StartsWith("m_rgammo", StringComparison.Ordinal)) return 102;
        if (low is "mp" or "level" or "exp") return 95;
        if (low is "max_health" or "max_hp" or "max_mp") return 80;
        if (low is "gravity" or "frags" or "speed") return 70;
        return 0;
    }

    static string? FriendlyBlueprintZhLabel(string fieldName)
    {
        string low = fieldName.ToLowerInvariant();
        if (low == "m_iclip") return "弹匣子弹";
        if (low == "m_rgammo" || low.StartsWith("m_rgammo[", StringComparison.Ordinal)) return "备用子弹";
        if (low == "money") return "金钱";
        if (low == "health") return "生命值";
        if (low == "max_health") return "最大生命值";
        if (low == "armorvalue") return "护甲数值";
        if (low == "gravity") return "重力";
        if (low == "frags") return "击杀/得分";
        return null;
    }

    static bool IsEquippedSlotField(BoundBlueprintField field)
    {
        if (field.Category.Equals("equipment", StringComparison.OrdinalIgnoreCase)) return true;
        string low = field.FieldName.ToLowerInvariant();
        return low.StartsWith("equip_", StringComparison.Ordinal)
            || low is "weapon" or "armor" or "helmet" or "shield" or "accessory" or "carry_item";
    }

    /// <summary>
    /// Promotes non-noise fields of a live-bound native struct instance into Quick Panel writable/lockable attributes
    /// using their official recovered field names (optionally enriched with Chinese labels and equipped item ID->Name),
    /// prioritizing core survival, economy, growth, combat, movement, and active equipped slots. Zero memory writes.
    /// </summary>
    public IReadOnlyList<string> PromoteBoundBlueprintInstance(
        BoundBlueprintInstance instance,
        Func<string, string?>? zhResolver = null,
        int maxFields = 16,
        IReadOnlyDictionary<int, string>? itemIdNameLookup = null)
    {
        ArgumentNullException.ThrowIfNull(instance);
        var ids = new List<string>();
        int cap = Math.Max(1, maxFields);
        var nonNoise = instance.Fields
            .Where(f => !f.IsLikelyInternalNoise && !IsInternalEngineBlueprintField(f.FieldName))
            .ToArray();
        // Reserve up to 4 slots for non-zero equipped item fields so the player can inspect/swap worn gear directly!
        var activeEquips = nonNoise
            .Where(f => IsEquippedSlotField(f) && int.TryParse(f.CurrentValue, out int eqId) && eqId is > 0 and <= 100_000)
            .OrderBy(f => f.OffsetBytes)
            .Take(Math.Min(4, Math.Max(0, cap / 3)))
            .ToArray();
        var activeEquipSet = new HashSet<ulong>(activeEquips.Select(f => f.Address));
        int coreCap = Math.Max(1, cap - activeEquips.Length);
        var coreFields = nonNoise
            .Where(f => !activeEquipSet.Contains(f.Address))
            .OrderByDescending(ScorePromotedBlueprintField)
            .ThenByDescending(f => f.IsLikelyGameplay ? 1 : 0)
            .ThenByDescending(f => BlueprintCategoryRank(f.Category))
            .ThenBy(f => f.OffsetBytes)
            .Take(coreCap);

        foreach (var f in coreFields.Concat(activeEquips))
        {
            string lookupKey = f.FieldName.Contains('[') ? f.FieldName[..f.FieldName.IndexOf('[')] : f.FieldName;
            string shownFieldName = f.DynamicResolver != null && f.FieldName.Contains('[') ? lookupKey : f.FieldName;
            string? zh = FriendlyBlueprintZhLabel(shownFieldName) ?? zhResolver?.Invoke(lookupKey);
            string equipSuffix = "";
            if (IsEquippedSlotField(f) && itemIdNameLookup != null
                && int.TryParse(f.CurrentValue, out int itemId) && itemId > 0
                && itemIdNameLookup.TryGetValue(itemId, out string? itemName)
                && !string.IsNullOrWhiteSpace(itemName))
            {
                equipSuffix = $" · 当前#{itemId}:{itemName}";
            }
            string display = !string.IsNullOrWhiteSpace(zh)
                ? $"{zh} ({shownFieldName}{equipSuffix})"
                : $"{shownFieldName}{equipSuffix}";
            if (!string.IsNullOrWhiteSpace(instance.InstanceLabel))
                display = $"{instance.InstanceLabel} · {display}";
            string dynamicNote = f.DynamicResolver != null ? " · 随当前装备动态追踪" : "";
            try
            {
                string id = PromoteAdaptiveField(
                    f.Address,
                    f.Kind,
                    display,
                    $"原生代码反演正式字段 +{f.OffsetBytes:X}{dynamicNote} · {instance.Evidence}；点击应用并核对游戏效果后可锁定。",
                    dynamicResolver: f.DynamicResolver);
                ids.Add(id);
            }
            catch (InvalidOperationException) { }
        }
        return ids;
    }

    /// <summary>
    /// Promotes readable non-noise static global variables recovered from native code into Quick Panel attributes.
    /// Strictly read-only (zero memory writes).
    /// </summary>
    public IReadOnlyList<string> PromoteStaticBlueprintGlobals(
        IReadOnlyList<NativeStaticGlobalField> globals,
        Func<string, string?>? zhResolver = null,
        int maxFields = 16)
    {
        ArgumentNullException.ThrowIfNull(globals);
        var ids = new List<string>();
        foreach (var g in globals.Where(x => x.Category != "internal_noise").Take(Math.Max(1, maxFields)))
        {
            string? zh = zhResolver?.Invoke(g.FieldName);
            string display = !string.IsNullOrWhiteSpace(zh) ? $"{zh} ({g.FieldName})" : g.FieldName;
            try
            {
                string id = PromoteAdaptiveField(
                    g.Address,
                    g.Kind,
                    display,
                    $"原生代码静态全局 0x{g.Address:X}（只读定位）；点击应用并核对游戏效果后可锁定。");
                ids.Add(id);
            }
            catch (InvalidOperationException) { }
        }
        return ids;
    }

    /// <summary>
    /// Reads a neighbor scalar slot from target memory and tracks it in the preferred observation list without modifying memory or auto-confirming.
    /// </summary>
    public string TrackObservedNeighbor(ulong address, NumberKind kind, string? label = null)
    {
        string id = Key(address, kind);
        var bytes = new byte[Numbers.Size(kind)];
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (!memory.IsAlive)
                throw new InvalidOperationException("游戏进程已退出，无法加入邻域观察。");
            if (!memory.Read(address, bytes, bytes.Length))
                throw new InvalidOperationException("该邻域地址当前无法读取。");

            double now = clock.Elapsed.TotalSeconds;
            string cleanLabel = string.IsNullOrWhiteSpace(label) ? "邻域观察数值" : label.Trim();
            if (!candidates.TryGetValue(id, out var candidate))
            {
                if (candidates.Count >= options.MaxCandidates)
                {
                    var victim = candidates.Values
                        .Where(c => !c.Confirmed && c.LockedBytes == null)
                        .OrderBy(c => c.NumericPriority)
                        .ThenBy(c => c.LastRead)
                        .FirstOrDefault();
                    if (victim != null) candidates.Remove(victim.Id);
                }
                if (candidates.Count >= options.MaxCandidates)
                    throw new InvalidOperationException("候选观察列表已满。");
                candidate = new Candidate
                {
                    Id = id,
                    Address = address,
                    Kind = kind,
                    Name = cleanLabel,
                    Evidence = "由邻域结构加入观察；核对名称和归属后再确认写入。",
                    LastBytes = bytes,
                    LastRead = now,
                    NumericPriority = Numbers.PreferredObservationPriority,
                };
                candidate.History.Add(new Observation(now, Numbers.Format(bytes, kind), Numbers.Decode(bytes, kind)));
                candidates[id] = candidate;
            }
            else
            {
                if (!candidate.Confirmed && (candidate.Name == "待辨认数值" || string.IsNullOrWhiteSpace(candidate.Name)))
                    candidate.Name = cleanLabel;
                candidate.NumericPriority = Math.Max(candidate.NumericPriority, Numbers.PreferredObservationPriority);
                Observe(candidate, bytes, now);
            }
            exactDisplayedIds?.Add(id);
            return id;
        }
    }

    public async ValueTask DisposeAsync()
    {
        await lifecycle.WaitAsync();
        try
        {
            lock (gate)
            {
                if (disposed) return;
                disposed = true;
                running = false;
                bisectFrozenBytes.Clear();
                foreach (var c in candidates.Values) c.LockedBytes = null;
            }
            try { await StopWorkerAsync(); }
            catch { }
            finally
            {
                lock (gate)
                {
                    ClearUnknownSnapshotLocked();
                    ClearExactSpillLocked();
                    ClearUndoHistoryLocked();
                }
                memory.Dispose();
            }
        }
        finally { lifecycle.Release(); }
    }
}
