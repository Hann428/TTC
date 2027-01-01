// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CheatL.Core;

namespace CheatL.GodotProbe;

internal readonly record struct VehSlotStatus(
    bool Armed,
    bool DisarmedByGuard,
    long InterceptCount,
    ulong LastWriterRip,
    string Reason);

/// <summary>
/// Pure slot-ownership coordinator for up to 4 hardware debug registers (DR0-DR3) shared across
/// multiple independent host clients (e.g. hardware lock session + code-patch DR0 observer) targeting the same PID.
/// </summary>
internal sealed class VehSlotCoordinator(int capacity = 4)
{
    readonly Dictionary<(long ClientId, string Identity, string Field), int> assigned = [];
    readonly (long ClientId, string Identity, string Field)?[] owners = new (long, string, string)?[capacity];

    public int Capacity => owners.Length;

    public int TryGetOrAllocate(long clientId, (string Identity, string Field) key)
    {
        var scoped = (clientId, key.Identity, key.Field);
        if (assigned.TryGetValue(scoped, out int existing))
            return existing;
        int free = Array.IndexOf(owners, null);
        if (free < 0) return -1;
        assigned[scoped] = free;
        owners[free] = scoped;
        return free;
    }

    public bool TryRemove(long clientId, (string Identity, string Field) key, out int slotIdx)
    {
        var scoped = (clientId, key.Identity, key.Field);
        if (!assigned.Remove(scoped, out slotIdx))
            return false;
        owners[slotIdx] = null;
        return true;
    }

    public List<int> RemoveAllForClient(long clientId)
    {
        var freed = new List<int>();
        for (int i = 0; i < owners.Length; i++)
        {
            if (owners[i] is { } owner && owner.ClientId == clientId)
            {
                assigned.Remove(owner);
                owners[i] = null;
                freed.Add(i);
            }
        }
        return freed;
    }

    public void Clear()
    {
        assigned.Clear();
        Array.Fill(owners, null);
    }

    public (long ClientId, string Identity, string Field)? GetOwner(int slotIdx) =>
        slotIdx >= 0 && slotIdx < owners.Length ? owners[slotIdx] : null;

    public int CountForClient(long clientId)
    {
        int count = 0;
        for (int i = 0; i < owners.Length; i++)
            if (owners[i] is { } o && o.ClientId == clientId) count++;
        return count;
    }
}

/// <summary>
/// Cross-game generic x64 hardware write-breakpoint (DR0-DR3) host backed by CheatL.VehGuard.dll.
/// Scoped client handle backed by a ref-counted per-(PID, StartTicks) shared coordinator so
/// lock sessions and code-patch DR0 observers safely share DR0-DR3 without clobbering each other's slots or shared memory.
/// </summary>
internal sealed unsafe class VehWriteGuardClient : IDisposable
{
    const uint VgMagic = 0x434C5648u; // 'CLVH'
    const uint VgVersion = 1u;
    const int MaxSlots = 4;
    const int MaxGuards = 8;
    const ulong LeaseDurationMs = 60_000;

    const int StatusVehInstalled = 1 << 0;
    const int StatusLeaseExpired = 1 << 1;
    const int StatusDebuggerConflict = 1 << 2;
    const int StatusHostDead = 1 << 3;
    const int StatusStopped = 1 << 4;
    const int StatusDrApplyFailed = 1 << 5;
    internal const int StatusUnsafeLeak = 1 << 6;
    const int StatusStopRequested = 1 << 7;

    internal static bool CanSafeFreeLeftoverModule(bool validHeader, int statusFlags) =>
        validHeader && (statusFlags & StatusStopped) != 0 && (statusFlags & StatusUnsafeLeak) == 0;
    const byte WatchObserveOnlyFlag = 0x80;
    const byte WatchAccessReadWriteFlag = 0x40;

    const uint ProcessCreateThread = 0x0002;
    const uint ProcessVmOperation = 0x0008;
    const uint ProcessVmRead = 0x0010;
    const uint ProcessVmWrite = 0x0020;
    const uint ProcessDupHandle = 0x0040;
    const uint ProcessQueryInformation = 0x0400;
    const uint ProcessSynchronize = 0x00100000;
    const uint DuplicateCloseSource = 0x00000001;
    const uint MemCommit = 0x1000;
    const uint MemReserve = 0x2000;
    const uint MemRelease = 0x8000;
    const uint PageReadWrite = 0x04;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct NativePrecheck
    {
        public ulong Address;
        public byte Size;
        public fixed byte Reserved[7];
        public fixed byte Expected[8];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct NativeSlot
    {
        public ulong Address;
        public byte Size;
        public byte WatchSize;
        public byte GuardCount;
        public byte DisarmedByGuard;
        public uint Generation;
        public fixed byte TargetBytes[8];
        public long InterceptCount;
        public ulong LastWriterRip;
        public fixed byte GuardsRaw[MaxGuards * 24]; // 8 * sizeof(NativePrecheck) = 192 bytes
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct NativeSharedState
    {
        public uint Magic;
        public uint Version;
        public int ArmedMask;
        public int ConfigEpoch;
        public ulong HostProcessHandle;
        public ulong LeaseDeadlineTick64;
        public int StatusFlags;
        public int ActiveThreadCount;
        public int AppliedEpoch;
        public int DiagSnapThreads;
        public int DiagOpenFail;
        public int DiagSuspendFail;
        public int DiagLastError;
        public int DiagWantMask;
        public fixed byte SlotsRaw[MaxSlots * 232]; // 4 * sizeof(NativeSlot) = 928 bytes; total = 992 bytes
    }

    static long nextClientId;
    static readonly object PoolGate = new();
    static readonly Dictionary<(int Pid, long StartTicks), SharedProcessGuard> ActiveHosts = [];

    readonly long clientId = Interlocked.Increment(ref nextClientId);
    readonly object clientGate = new();
    SharedProcessGuard? attachedHost;
    bool disposed;

    internal static int SlotStride => sizeof(NativeSlot);
    internal static int SharedSize => sizeof(NativeSharedState);

    public VehSlotStatus TryObserveSlot(
        IMemorySource source,
        (string Identity, string Field) key,
        ulong address,
        int valueSize,
        IReadOnlyList<(ulong Address, byte[] Expected)>? guards = null,
        bool captureReadWrite = false)
    {
        if (valueSize is not (1 or 2 or 4 or 8))
            return new(false, false, 0, 0, "硬件写入观察未启用：宽度不支持");
        Span<byte> zeroTarget = stackalloc byte[valueSize];
        return TrySyncSlotCore(source, key, address, zeroTarget, guards ?? [], observeOnly: true, captureReadWrite: captureReadWrite);
    }

    public VehSlotStatus TrySyncSlot(
        IMemorySource source,
        (string Identity, string Field) key,
        ulong address,
        ReadOnlySpan<byte> targetBytes,
        IReadOnlyList<(ulong Address, byte[] Expected)> guards)
        => TrySyncSlotCore(source, key, address, targetBytes, guards, observeOnly: false, captureReadWrite: false);

    VehSlotStatus TrySyncSlotCore(
        IMemorySource source,
        (string Identity, string Field) key,
        ulong address,
        ReadOnlySpan<byte> targetBytes,
        IReadOnlyList<(ulong Address, byte[] Expected)> guards,
        bool observeOnly,
        bool captureReadWrite)
    {
        if (source is not NativeMemorySource || !source.IsAlive)
            return new(false, false, 0, 0, "仅对真实活体进程启用硬件写拦截");

        int size = targetBytes.Length;
        bool exactAligned = (address & (ulong)(size - 1)) == 0;
        int watchSize = (size == 8 && !exactAligned && (address & 3UL) == 0) ? 4 : size;
        byte encodedWatchSize = observeOnly
            ? (byte)(watchSize | WatchObserveOnlyFlag | (captureReadWrite ? WatchAccessReadWriteFlag : 0))
            : (byte)watchSize;
        if (size is not (1 or 2 or 4 or 8) || address < 0x10000UL || address >= 0x00007FFFFFFFFFFFUL
            || (address & (ulong)(watchSize - 1)) != 0)
            return new(false, false, 0, 0, "硬件写拦截未启用：目标地址未对齐或宽度不支持");

        if (guards.Count > MaxGuards || guards.Any(g => g.Address < 0x10000UL || g.Expected.Length is < 1 or > 8))
            return new(false, false, 0, 0, "硬件写拦截未启用：前哨守卫数量或长度超出上限");

        SharedProcessGuard? host = EnsureAttachedHost(source.ProcessId, source.StartTicks);
        if (host == null)
            return new(false, false, 0, 0, "硬件写拦截客户端已释放");

        return host.TrySyncSlot(clientId, source, key, address, targetBytes, watchSize, encodedWatchSize, guards, observeOnly);
    }

    public void RefreshLease()
    {
        SharedProcessGuard? host;
        lock (clientGate) host = attachedHost;
        host?.RefreshLease();
    }

    public void DisarmKey((string Identity, string Field) key)
    {
        SharedProcessGuard? host;
        lock (clientGate) host = attachedHost;
        host?.DisarmKey(clientId, key);
    }

    public void DisarmAll()
    {
        SharedProcessGuard? host;
        lock (clientGate) host = attachedHost;
        host?.DisarmAllForClient(clientId);
    }

    public void Dispose()
    {
        SharedProcessGuard? toRelease;
        lock (clientGate)
        {
            disposed = true;
            toRelease = attachedHost;
            attachedHost = null;
        }
        if (toRelease != null)
            ReleaseHost(toRelease, clientId);
    }

    SharedProcessGuard? EnsureAttachedHost(int pid, long startTicks)
    {
        SharedProcessGuard? previousToRelease = null;
        SharedProcessGuard? current;
        lock (clientGate)
        {
            if (disposed) return null;
            if (attachedHost != null && attachedHost.Pid == pid && attachedHost.StartTicks == startTicks)
                return attachedHost;
            previousToRelease = attachedHost;
            attachedHost = AcquireHost(pid, startTicks);
            current = attachedHost;
        }
        if (previousToRelease != null)
            ReleaseHost(previousToRelease, clientId);
        return current;
    }

    static SharedProcessGuard AcquireHost(int pid, long startTicks)
    {
        lock (PoolGate)
        {
            var hostKey = (pid, startTicks);
            if (!ActiveHosts.TryGetValue(hostKey, out var host))
            {
                host = new SharedProcessGuard(pid, startTicks);
                ActiveHosts[hostKey] = host;
            }
            host.RefCount++;
            return host;
        }
    }

    static void ReleaseHost(SharedProcessGuard host, long ownerClientId)
    {
        host.DisarmAllForClient(ownerClientId);
        bool shouldTearDown = false;
        lock (PoolGate)
        {
            host.RefCount--;
            if (host.RefCount <= 0)
            {
                var hostKey = (host.Pid, host.StartTicks);
                if (ActiveHosts.TryGetValue(hostKey, out var current) && ReferenceEquals(current, host))
                    ActiveHosts.Remove(hostKey);
                shouldTearDown = true;
            }
        }
        if (shouldTearDown)
            host.ReleaseSharedView();
    }

    sealed class SharedProcessGuard(int pid, long startTicks)
    {
        readonly object gate = new();
        readonly VehSlotCoordinator coordinator = new(MaxSlots);
        readonly Dictionary<(long ClientId, string Identity, string Field), long> lastInterceptCounts = [];

        public int Pid { get; } = pid;
        public long StartTicks { get; } = startTicks;
        public int RefCount;

        bool permanentlyDisabled;
        string disabledReason = "";
        bool injected;
        MemoryMappedFile? mappedFile;
        MemoryMappedViewAccessor? view;
        byte* viewPtr;
        IntPtr reapplyEventHandle;

        public VehSlotStatus TrySyncSlot(
            long clientId,
            IMemorySource source,
            (string Identity, string Field) key,
            ulong address,
            ReadOnlySpan<byte> targetBytes,
            int watchSize,
            byte encodedWatchSize,
            IReadOnlyList<(ulong Address, byte[] Expected)> guards,
            bool observeOnly)
        {
            lock (gate)
            {
                if (permanentlyDisabled)
                    return new(false, false, 0, 0, disabledReason);

                if (!EnsureInjected(source))
                    return new(false, false, 0, 0, disabledReason);

                if (viewPtr == null)
                    return new(false, false, 0, 0, "硬件写拦截不可用：共享控制区为空");

                var state = (NativeSharedState*)viewPtr;
                if (Volatile.Read(ref state->Magic) != VgMagic || Volatile.Read(ref state->Version) != VgVersion)
                {
                    Fail("硬件写拦截共享控制区头校验失效，退回外部轮询");
                    return new(false, false, 0, 0, disabledReason);
                }
                int flags = Volatile.Read(ref state->StatusFlags);
                if ((flags & StatusDebuggerConflict) != 0)
                {
                    Fail("检测到调试器或已有硬件断点占用，退回外部轮询");
                    return new(false, false, 0, 0, disabledReason);
                }
                if ((flags & StatusDrApplyFailed) != 0)
                {
                    Fail("硬件断点写入线程上下文失败（SetThreadContext 拒绝），退回外部轮询");
                    return new(false, false, 0, 0, disabledReason);
                }
                if ((flags & (StatusStopped | StatusHostDead | StatusLeaseExpired)) != 0)
                {
                    Fail($"硬件写拦截会话已失效（flags=0x{flags:X}），退回外部轮询");
                    return new(false, false, 0, 0, disabledReason);
                }

                int slotIdx = coordinator.TryGetOrAllocate(clientId, key);
                if (slotIdx < 0)
                    return new(false, false, 0, 0, "硬件断点槽位已满（最多 4 项），本项保持外部锁定");

                int size = targetBytes.Length;
                var slot = GetSlot(state, slotIdx);
                byte disarmCode = Volatile.Read(ref slot->DisarmedByGuard);
                long intercepts = Volatile.Read(ref slot->InterceptCount);
                ulong lastRip = Volatile.Read(ref slot->LastWriterRip);

                if (disarmCode != 0 && slot->Address == address && slot->Size == size)
                {
                    Volatile.Write(ref slot->DisarmedByGuard, 0);
                    Interlocked.And(ref state->ArmedMask, ~(1 << slotIdx));
                    Interlocked.Increment(ref state->ConfigEpoch);
                    RenewLease(state);
                    string disarmDetail = disarmCode >= 2 ? $"前哨守卫 #{disarmCode - 2} 失配" : "目标或守卫不可读";
                    return new(false, true, intercepts, lastRip, $"硬件写入守卫撤防（{disarmDetail}），等待重新核对归属");
                }

                bool needsConfigUpdate = slot->Address != address
                    || slot->Size != size
                    || slot->WatchSize != encodedWatchSize
                    || slot->GuardCount != guards.Count
                    || (!observeOnly && !SpanEquals(slot->TargetBytes, targetBytes))
                    || !GuardsEqual(slot, guards)
                    || (Volatile.Read(ref state->ArmedMask) & (1 << slotIdx)) == 0;

                if (needsConfigUpdate)
                {
                    // Disarm bit first and sync epoch when changing address so no active DRx hits a stale address mid-update.
                    bool hadArmed = (Volatile.Read(ref state->ArmedMask) & (1 << slotIdx)) != 0;
                    bool addressChanged = slot->Address != 0 && slot->Address != address;
                    Interlocked.And(ref state->ArmedMask, ~(1 << slotIdx));
                    if (hadArmed && addressChanged)
                    {
                        int disarmEpoch = Interlocked.Increment(ref state->ConfigEpoch);
                        WaitForAppliedEpoch(state, source.ProcessId, disarmEpoch, 60);
                        if (Volatile.Read(ref state->AppliedEpoch) < disarmEpoch)
                        {
                            RenewLease(state);
                            return new(false, false, intercepts, lastRip, "硬件写拦截等待旧地址撤防同步，本轮暂不重装");
                        }
                    }
                    Volatile.Write(ref slot->DisarmedByGuard, 0);
                    if (addressChanged || !hadArmed)
                    {
                        Volatile.Write(ref slot->InterceptCount, 0);
                        Volatile.Write(ref slot->LastWriterRip, 0);
                        intercepts = 0;
                        lastRip = 0;
                    }
                    // Seqlock write protocol: odd generation signals writer in progress so WriterProc never sees torn slot/guards.
                    uint genBefore = Volatile.Read(ref slot->Generation);
                    uint genOdd = (genBefore & 1u) != 0 ? genBefore : genBefore + 1u;
                    Volatile.Write(ref slot->Generation, genOdd);
                    Interlocked.MemoryBarrier();
                    slot->Address = address;
                    slot->Size = (byte)size;
                    slot->WatchSize = encodedWatchSize;
                    slot->GuardCount = (byte)guards.Count;
                    for (int b = 0; b < 8; b++)
                        slot->TargetBytes[b] = b < size ? targetBytes[b] : (byte)0;

                    var guardPtr = (NativePrecheck*)slot->GuardsRaw;
                    for (int g = 0; g < guards.Count; g++)
                    {
                        var src = guards[g];
                        guardPtr[g].Address = src.Address;
                        guardPtr[g].Size = (byte)src.Expected.Length;
                        for (int b = 0; b < 8; b++)
                            guardPtr[g].Expected[b] = b < src.Expected.Length ? src.Expected[b] : (byte)0;
                    }
                    Interlocked.MemoryBarrier();
                    Volatile.Write(ref slot->Generation, genOdd + 1u);
                    Interlocked.Or(ref state->ArmedMask, 1 << slotIdx);
                    int targetEpoch = Interlocked.Increment(ref state->ConfigEpoch);
                    WaitForAppliedEpoch(state, source.ProcessId, targetEpoch, 120);
                }

                RenewLease(state);
                lastInterceptCounts[(clientId, key.Identity, key.Field)] = intercepts;
                int activeThreads = Volatile.Read(ref state->ActiveThreadCount);
                int appliedEpochNow = Volatile.Read(ref state->AppliedEpoch);
                int cfgEpochNow = Volatile.Read(ref state->ConfigEpoch);
                if (appliedEpochNow < cfgEpochNow)
                {
                    int rawWant = Volatile.Read(ref state->DiagWantMask);
                    int curFlags = Volatile.Read(ref state->StatusFlags);
                    return new(false, false, intercepts, lastRip,
                        $"硬件写拦截等待线程同步（ep={appliedEpochNow}/{cfgEpochNow}, stg={rawWant >> 16}, it={(rawWant >> 8) & 0xFF}, flg=0x{curFlags:X}, snap={Volatile.Read(ref state->DiagSnapThreads)}），本轮外部护航");
                }
                if (activeThreads == 0)
                {
                    int snap = Volatile.Read(ref state->DiagSnapThreads);
                    int openFail = Volatile.Read(ref state->DiagOpenFail);
                    int suspFail = Volatile.Read(ref state->DiagSuspendFail);
                    int err = Volatile.Read(ref state->DiagLastError);
                    int want = Volatile.Read(ref state->DiagWantMask);
                    return new(false, false, intercepts, lastRip,
                        $"硬件写拦截未命中线程（0 线程：snap={snap}, openFail={openFail}, suspFail={suspFail}, want=0x{want:X}, err={err}, ep={appliedEpochNow}/{cfgEpochNow}），退回外部锁定");
                }
                string ripLabel = FormatRip(source, lastRip);
                string alignSuffix = watchSize != size ? " · 4B监视" : "";
                return new(true, false, intercepts, lastRip,
                    intercepts > 0
                        ? $"硬件写拦截保护中（已拦 {intercepts} 次覆写 · {ripLabel} · {activeThreads} 线程{alignSuffix}）"
                        : $"硬件写拦截保护中（DR 写入断点已就绪 · {activeThreads} 线程{alignSuffix}）");
            }
        }

        public void RefreshLease()
        {
            lock (gate)
            {
                if (viewPtr == null || permanentlyDisabled) return;
                RenewLease((NativeSharedState*)viewPtr);
            }
        }

        public void DisarmKey(long clientId, (string Identity, string Field) key)
        {
            lock (gate)
            {
                if (!coordinator.TryRemove(clientId, key, out int slotIdx)) return;
                lastInterceptCounts.Remove((clientId, key.Identity, key.Field));
                if (viewPtr != null)
                {
                    var state = (NativeSharedState*)viewPtr;
                    Interlocked.And(ref state->ArmedMask, ~(1 << slotIdx));
                    int disarmEpoch = Interlocked.Increment(ref state->ConfigEpoch);
                    if (Pid > 0) WaitForAppliedEpoch(state, Pid, disarmEpoch, 60);
                    ClearNativeSlot(state, slotIdx);
                }
            }
        }

        public void DisarmAllForClient(long clientId)
        {
            lock (gate)
            {
                var freed = coordinator.RemoveAllForClient(clientId);
                foreach (var k in lastInterceptCounts.Keys.Where(x => x.ClientId == clientId).ToArray())
                    lastInterceptCounts.Remove(k);
                if (freed.Count == 0 || viewPtr == null) return;

                var state = (NativeSharedState*)viewPtr;
                int clearMask = 0;
                foreach (int s in freed)
                    clearMask |= 1 << s;
                Interlocked.And(ref state->ArmedMask, ~clearMask);
                int disarmEpoch = Interlocked.Increment(ref state->ConfigEpoch);
                if (Pid > 0) WaitForAppliedEpoch(state, Pid, disarmEpoch, 60);
                foreach (int s in freed)
                    ClearNativeSlot(state, s);
            }
        }

        static void ClearNativeSlot(NativeSharedState* state, int slotIdx)
        {
            var slot = GetSlot(state, slotIdx);
            uint genBefore = Volatile.Read(ref slot->Generation);
            uint genOdd = (genBefore & 1u) != 0 ? genBefore : genBefore + 1u;
            Volatile.Write(ref slot->Generation, genOdd);
            Interlocked.MemoryBarrier();
            slot->Address = 0;
            slot->GuardCount = 0;
            Volatile.Write(ref slot->InterceptCount, 0);
            Volatile.Write(ref slot->LastWriterRip, 0);
            Volatile.Write(ref slot->DisarmedByGuard, 0);
            Interlocked.MemoryBarrier();
            Volatile.Write(ref slot->Generation, genOdd + 1u);
        }

        void SignalReapplyEvent(int targetPid)
        {
            if (reapplyEventHandle == IntPtr.Zero)
                reapplyEventHandle = OpenEventW(EventModifyState, false, $"Local\\CheatL_VehGuard_Evt_{targetPid}");
            if (reapplyEventHandle != IntPtr.Zero)
                SetEvent(reapplyEventHandle);
        }

        void WaitForAppliedEpoch(NativeSharedState* state, int targetPid, int targetEpoch, int timeoutMs)
        {
            SignalReapplyEvent(targetPid);
            var waitSw = Stopwatch.StartNew();
            int spins = 0;
            while (Volatile.Read(ref state->AppliedEpoch) < targetEpoch && waitSw.ElapsedMilliseconds < timeoutMs)
            {
                if (spins++ < 64)
                {
                    Thread.SpinWait(64);
                    SignalReapplyEvent(targetPid);
                }
                else
                {
                    Thread.Sleep(1);
                }
            }
        }

        bool EnsureInjected(IMemorySource source)
        {
            if (injected && viewPtr != null) return true;

            if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
                return Fail("仅 Windows 64 位桌面端支持硬件写拦截");

            var acReport = AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules);
            if (acReport.Level != AntiCheatEvidenceLevel.NotObserved)
                return Fail($"检测到反作弊或检查不完整（{acReport.Summary}），退回外部锁定");

            IntPtr targetHandle = OpenProcess(
                ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation | ProcessVmRead | ProcessVmWrite | ProcessDupHandle,
                false, source.ProcessId);
            if (targetHandle == IntPtr.Zero)
                return Fail("目标进程权限不足，退回外部锁定");

            IntPtr remoteAlloc = IntPtr.Zero;
            IntPtr remoteThread = IntPtr.Zero;
            IntPtr dupHost = IntPtr.Zero;
            bool dupHostTransferredToTarget = false;
            bool safeToFreeRemoteAlloc = true;
            try
            {
                if (source.StartTicks > 0 && (!GetProcessTimes(targetHandle, out long creationFileTime, out _, out _, out _)
                    || creationFileTime < 0
                    || creationFileTime > 2650467743999999999L
                    || DateTime.FromFileTimeUtc(creationFileTime).Ticks != source.StartTicks))
                    return Fail("目标进程已退出或 PID 已复用，安全中止注入");

                if (!IsWow64Process(targetHandle, out bool wow64) || wow64)
                    return Fail("仅支持 64 位目标进程，退回外部锁定");

                if (viewPtr == null)
                {
                    string mapName = $"Local\\CheatL_VehGuard_{source.ProcessId}";
                    mappedFile = MemoryMappedFile.CreateOrOpen(mapName, SharedSize, MemoryMappedFileAccess.ReadWrite);
                    view = mappedFile.CreateViewAccessor(0, SharedSize, MemoryMappedFileAccess.ReadWrite);
                    byte* basePtr = null;
                    view.SafeMemoryMappedViewHandle.AcquirePointer(ref basePtr);
                    viewPtr = basePtr;
                }

                string dllPath = MaterializeGuardDll();
                IntPtr k32 = GetModuleHandleW("kernel32.dll");
                var probeInit = ProbeMappedGuardModule(source.ProcessId);
                if (probeInit.Outcome == GuardModuleProbeOutcome.Error)
                    return Fail("枚举目标进程模块失败，为防止并发干扰退回外部锁定");
                if (probeInit.Outcome == GuardModuleProbeOutcome.Found)
                {
                    var curShared = (NativeSharedState*)viewPtr;
                    bool validHeader = curShared->Magic == VgMagic && curShared->Version == VgVersion;
                    if (validHeader)
                    {
                        Volatile.Write(ref curShared->ArmedMask, 0);
                        Volatile.Write(ref curShared->LeaseDeadlineTick64, 0);
                        Interlocked.Or(ref curShared->StatusFlags, StatusStopRequested);
                        Interlocked.Increment(ref curShared->ConfigEpoch);
                        SignalReapplyEvent(source.ProcessId);
                    }

                    // Wait beyond veh_guard.cpp's 1.0s worker/writer/VEH drain budget for safe self-unload;
                    // NEVER force-unload via remote FreeLibrary (which can unmap code under live teardown threads).
                    GuardModuleProbeOutcome lastOutcome = GuardModuleProbeOutcome.Found;
                    for (int w = 0; w < 130; w++)
                    {
                        lastOutcome = ProbeMappedGuardModule(source.ProcessId).Outcome;
                        if (lastOutcome == GuardModuleProbeOutcome.NotFound)
                            break;
                        Thread.Sleep(10);
                    }
                    if (lastOutcome != GuardModuleProbeOutcome.NotFound)
                        return Fail("目标进程残留上一轮硬件写拦截模块且未能安全自卸载，退回外部锁定");
                }

                if (viewPtr != null)
                {
                    new Span<byte>(viewPtr, SharedSize).Clear();
                    var state = (NativeSharedState*)viewPtr;
                    state->Magic = VgMagic;
                    state->Version = VgVersion;
                    RenewLease(state);
                    if (DuplicateHandle(GetCurrentProcess(), GetCurrentProcess(), targetHandle, out IntPtr duplicated,
                        ProcessSynchronize, false, 0))
                    {
                        dupHost = duplicated;
                        state->HostProcessHandle = (ulong)dupHost;
                    }
                }

                byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
                remoteAlloc = VirtualAllocEx(targetHandle, IntPtr.Zero, (nuint)pathBytes.Length, MemCommit | MemReserve, PageReadWrite);
                if (remoteAlloc == IntPtr.Zero)
                    return Fail("无法在目标进程分配路径缓冲，退回外部锁定");

                if (!WriteProcessMemory(targetHandle, remoteAlloc, pathBytes, (nuint)pathBytes.Length, out nuint written)
                    || written != (nuint)pathBytes.Length)
                    return Fail("无法写入拦截模块路径，退回外部锁定");

                IntPtr loadLibrary = k32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(k32, "LoadLibraryW");
                if (loadLibrary == IntPtr.Zero)
                    return Fail("无法定位 LoadLibraryW，退回外部锁定");

                remoteThread = CreateRemoteThread(targetHandle, IntPtr.Zero, 0, loadLibrary, remoteAlloc, 0, out _);
                if (remoteThread == IntPtr.Zero)
                    return Fail("远程加载拦截模块被拒绝，退回外部锁定");

                uint waitResult = WaitForSingleObject(remoteThread, 3000);
                if (waitResult != 0u) // WAIT_OBJECT_0
                {
                    // Thread may still be executing LoadLibraryW reading remoteAlloc — NEVER free remoteAlloc!
                    safeToFreeRemoteAlloc = false;
                    return Fail($"远程加载拦截模块超时（wait=0x{waitResult:X}），退回外部锁定");
                }
                // On Win64, GetExitCodeThread returns only the low 32 bits of HMODULE; a 4 GiB-aligned base has low32 == 0.
                // Confirm against ProbeMappedGuardModule before treating remoteExit == 0 as LoadLibraryW failure.
                if (GetExitCodeThread(remoteThread, out uint remoteExit) && remoteExit == 0
                    && ProbeMappedGuardModule(source.ProcessId).Outcome == GuardModuleProbeOutcome.NotFound)
                    return Fail("目标进程 LoadLibraryW 返回失败，硬件写拦截模块未能加载，退回外部锁定");

                // LoadLibraryW succeeded and spawned WorkerProc, which now owns HostProcessHandle and closes it on teardown;
                // never invoke DuplicateCloseSource from host while WorkerProc may still be reading that handle.
                dupHostTransferredToTarget = true;
                var shared = (NativeSharedState*)viewPtr;
                for (int i = 0; i < 30; i++)
                {
                    int flags = Volatile.Read(ref shared->StatusFlags);
                    if ((flags & StatusDebuggerConflict) != 0)
                    {
                        Interlocked.Or(ref shared->StatusFlags, StatusStopRequested);
                        SignalReapplyEvent(source.ProcessId);
                        return Fail("检测到调试器占用硬件断点，退回外部锁定");
                    }
                    if ((flags & StatusVehInstalled) != 0)
                    {
                        injected = true;
                        return true;
                    }
                    Thread.Sleep(15);
                }
                Interlocked.Or(ref shared->StatusFlags, StatusStopRequested);
                SignalReapplyEvent(source.ProcessId);
                return Fail("拦截模块未能在超时前就绪，退回外部锁定");
            }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or System.ComponentModel.Win32Exception or InvalidOperationException or ArgumentOutOfRangeException)
            {
                return Fail($"硬件写拦截初始化失败（{ex.Message}），退回外部锁定");
            }
            finally
            {
                if (dupHost != IntPtr.Zero && !dupHostTransferredToTarget && safeToFreeRemoteAlloc)
                {
                    // Atomically claim HostProcessHandle so host and target WorkerProc can never double-close the same handle.
                    bool shouldClose = true;
                    if (viewPtr != null)
                    {
                        var st = (NativeSharedState*)viewPtr;
                        long claimed = Interlocked.Exchange(ref *(long*)&st->HostProcessHandle, 0L);
                        shouldClose = claimed == (long)dupHost;
                    }
                    if (shouldClose)
                        DuplicateHandle(targetHandle, dupHost, IntPtr.Zero, out _, 0, false, DuplicateCloseSource);
                }
                if (remoteThread != IntPtr.Zero) CloseHandle(remoteThread);
                if (remoteAlloc != IntPtr.Zero && safeToFreeRemoteAlloc) VirtualFreeEx(targetHandle, remoteAlloc, 0, MemRelease);
                CloseHandle(targetHandle);
            }
        }

        bool Fail(string reason)
        {
            permanentlyDisabled = true;
            disabledReason = reason;
            return false;
        }

        public void ReleaseSharedView()
        {
            lock (gate)
            {
                coordinator.Clear();
                lastInterceptCounts.Clear();
                injected = false;
                bool sameProcessStillAlive = Pid > 0 && IsTargetProcessIdentityUnchanged(Pid, StartTicks);
                if (viewPtr != null && view != null)
                {
                    if (sameProcessStillAlive)
                    {
                        try
                        {
                            var state = (NativeSharedState*)viewPtr;
                            if (Volatile.Read(ref state->Magic) == VgMagic && Volatile.Read(ref state->Version) == VgVersion)
                            {
                                Volatile.Write(ref state->ArmedMask, 0);
                                Volatile.Write(ref state->LeaseDeadlineTick64, 0);
                                Interlocked.Or(ref state->StatusFlags, StatusStopRequested);
                                Interlocked.Increment(ref state->ConfigEpoch);
                            }
                        }
                        catch { }
                        SignalReapplyEvent(Pid);
                    }
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
                    viewPtr = null;
                }
                if (reapplyEventHandle != IntPtr.Zero)
                {
                    if (sameProcessStillAlive)
                        try { SetEvent(reapplyEventHandle); } catch { }
                    CloseHandle(reapplyEventHandle);
                    reapplyEventHandle = IntPtr.Zero;
                }
                view?.Dispose();
                view = null;
                mappedFile?.Dispose();
                mappedFile = null;
            }
        }
    }

    static string FormatRip(IMemorySource source, ulong rip)
    {
        if (rip == 0) return "0x0";
        foreach (var mod in source.Modules)
        {
            if (mod.Length > 0 && rip >= mod.Address && rip < mod.Address + (ulong)mod.Length)
            {
                string name = Path.GetFileName(mod.Name);
                if (name.Length > 0)
                    return $"{name}+0x{rip - mod.Address:X}";
            }
        }
        return $"0x{rip:X}";
    }

    enum GuardModuleProbeOutcome { NotFound, Found, Error }

    static bool IsTargetProcessIdentityUnchanged(int pid, long expectedStartTicks)
    {
        if (pid <= 0) return false;
        IntPtr h = OpenProcess(ProcessQueryInformation, false, pid);
        if (h == IntPtr.Zero) return false;
        try
        {
            if (expectedStartTicks <= 0) return true;
            return GetProcessTimes(h, out long cft, out _, out _, out _)
                && cft >= 0
                && cft <= 2650467743999999999L
                && DateTime.FromFileTimeUtc(cft).Ticks == expectedStartTicks;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    static (GuardModuleProbeOutcome Outcome, IntPtr BaseAddress, string? FileName) ProbeMappedGuardModule(int pid)
    {
        for (int attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                using var proc = System.Diagnostics.Process.GetProcessById(pid);
                foreach (System.Diagnostics.ProcessModule mod in proc.Modules)
                {
                    if (string.Equals(mod.ModuleName, "CheatL.VehGuard.dll", StringComparison.OrdinalIgnoreCase))
                        return (GuardModuleProbeOutcome.Found, mod.BaseAddress, mod.FileName);
                }
                return (GuardModuleProbeOutcome.NotFound, IntPtr.Zero, null);
            }
            catch (ArgumentException)
            {
                return (GuardModuleProbeOutcome.NotFound, IntPtr.Zero, null);
            }
            catch (InvalidOperationException)
            {
                return (GuardModuleProbeOutcome.NotFound, IntPtr.Zero, null);
            }
            catch (System.ComponentModel.Win32Exception) when (attempt == 0)
            {
                Thread.Sleep(10);
            }
            catch
            {
                return (GuardModuleProbeOutcome.Error, IntPtr.Zero, null);
            }
        }
        return (GuardModuleProbeOutcome.Error, IntPtr.Zero, null);
    }

    internal static string MaterializeGuardDll(string? targetDirectory = null)
    {
        var assembly = typeof(VehWriteGuardClient).Assembly;
        using var stream = assembly.GetManifestResourceStream("CheatL.VehGuard.dll")
            ?? throw new InvalidDataException("缺少内嵌的 CheatL.VehGuard.dll 资源。");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] bytes = ms.ToArray();
        byte[] expectedHash = SHA256.HashData(bytes);
        string hashPrefix = Convert.ToHexString(expectedHash)[..12].ToLowerInvariant();
        string dir = targetDirectory ?? Path.Combine(Path.GetTempPath(), "CheatL", $"VehGuard-{hashPrefix}");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, "CheatL.VehGuard.dll");
        if (!FileMatchesHash(path, bytes.Length, expectedHash))
        {
            string tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, bytes);
            try { File.Move(tmp, path, overwrite: true); }
            catch (IOException)
            {
                try { File.Delete(tmp); } catch { }
                if (!FileMatchesHash(path, bytes.Length, expectedHash))
                    throw;
            }
        }
        return path;
    }

    static bool FileMatchesHash(string path, int expectedLength, ReadOnlySpan<byte> expectedHash)
    {
        if (!File.Exists(path)) return false;
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length != expectedLength) return false;
            return SHA256.HashData(fs).AsSpan().SequenceEqual(expectedHash);
        }
        catch (IOException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    static void RenewLease(NativeSharedState* state) =>
        Volatile.Write(ref state->LeaseDeadlineTick64, GetTickCount64() + LeaseDurationMs);

    static NativeSlot* GetSlot(NativeSharedState* state, int slotIdx) =>
        (NativeSlot*)(state->SlotsRaw + slotIdx * SlotStride);

    static bool SpanEquals(byte* ptr, ReadOnlySpan<byte> expected)
    {
        for (int i = 0; i < expected.Length; i++)
            if (ptr[i] != expected[i]) return false;
        return true;
    }

    static bool GuardsEqual(NativeSlot* slot, IReadOnlyList<(ulong Address, byte[] Expected)> guards)
    {
        var gPtr = (NativePrecheck*)slot->GuardsRaw;
        for (int i = 0; i < guards.Count; i++)
        {
            var g = guards[i];
            if (gPtr[i].Address != g.Address || gPtr[i].Size != g.Expected.Length) return false;
            if (!SpanEquals(gPtr[i].Expected, g.Expected)) return false;
        }
        return true;
    }

    const uint EventModifyState = 0x0002;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr OpenEventW(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, string name);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool SetEvent(IntPtr handle);

    [DllImport("kernel32.dll")]
    static extern ulong GetTickCount64();

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess, out IntPtr targetHandle,
        uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWow64Process(IntPtr process, [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAllocEx(IntPtr process, IntPtr address, nuint size, uint allocationType, uint protect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool VirtualFreeEx(IntPtr process, IntPtr address, nuint size, uint freeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WriteProcessMemory(IntPtr process, IntPtr baseAddress, byte[] buffer, nuint size, out nuint bytesWritten);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr module, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateRemoteThread(IntPtr process, IntPtr threadAttributes, nuint stackSize,
        IntPtr startAddress, IntPtr parameter, uint creationFlags, out uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr handle, uint milliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetExitCodeThread(IntPtr thread, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
}
