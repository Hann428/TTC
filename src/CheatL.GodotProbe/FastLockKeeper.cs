// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;
using CheatL.Core;

namespace CheatL.GodotProbe;

/// <summary>
/// Dedicated in-probe &lt;=1 ms high-frequency scalar lock keeper for live native processes.
/// Runs independently of the desktop JSON pipe and full IL2CPP/Mono/Godot discovery scans so
/// locked values (HP, ammo, stamina, resources) never suffer multi-second gaps while scans or UI redraws run.
/// Strictly verifies every object/context guard before every write and fails closed immediately on any guard mismatch.
/// </summary>
internal sealed class FastLockKeeper : IDisposable
{
    const uint ProcessVmRead = 0x0010;
    const uint ProcessVmWrite = 0x0020;
    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint StillActive = 259u;

    internal enum KeeperMode
    {
        Exact,
        NonDecreasing,
        ZeroClamp,
        GainMultiplier
    }

    internal sealed class Slot(
        (string Identity, string Field) key,
        ulong address,
        byte[] targetBytes,
        (ulong Address, byte[] Expected)[] guards,
        KeeperMode mode = KeeperMode.Exact,
        string scalarType = "",
        double gainMultiplier = 1.0)
    {
        public (string Identity, string Field) Key { get; } = key;
        public ulong Address { get; } = address;
        public byte[] TargetBytes { get; } = targetBytes;
        public (ulong Address, byte[] Expected)[] Guards { get; } = guards;
        public KeeperMode Mode { get; } = mode;
        public string ScalarType { get; } = scalarType;
        public double GainMultiplier { get; } = gainMultiplier;
        public volatile bool GuardBroken;
        public int ConsecutiveGuardFailures;
        public long RestoreCount;
        public readonly object StateGate = new();
    }

    internal const int MaxConsecutiveGuardFailures = 3;

    readonly object gate = new();
    volatile Slot[] activeSlots = [];
    volatile int targetPid;
    long targetStartTicks;
    volatile bool stopRequested;
    bool disposed;
    Thread? workerThread;
    readonly AutoResetEvent wakeEvent = new(false);

    public void UpdateSlots(IMemorySource source, IReadOnlyList<Slot> slots)
    {
        if (source is not NativeMemorySource || !source.IsAlive || slots.Count == 0)
        {
            Clear();
            return;
        }

        Slot[] snapshot = [.. slots];
        lock (gate)
        {
            if (disposed) return;
            bool processChanged = targetPid != source.ProcessId || targetStartTicks != source.StartTicks;
            targetPid = source.ProcessId;
            targetStartTicks = source.StartTicks;
            activeSlots = snapshot;
            stopRequested = false;

            if (processChanged && workerThread is { IsAlive: true })
            {
                // Wake worker so it re-opens the handle for the new process identity.
                wakeEvent.Set();
            }
            if (workerThread is not { IsAlive: true })
            {
                workerThread = new Thread(WorkerLoop)
                {
                    Name = "CheatL.FastLockKeeper.1ms",
                    IsBackground = true,
                    Priority = ThreadPriority.AboveNormal
                };
                workerThread.Start();
            }
            wakeEvent.Set();
        }
    }

    public void RemoveKey((string Identity, string Field) key)
    {
        lock (gate)
        {
            if (disposed) return;
            var cur = activeSlots;
            if (cur.Length == 0) return;
            var filtered = cur.Where(s => s.Key != key).ToArray();
            if (filtered.Length != cur.Length)
            {
                activeSlots = filtered;
                wakeEvent.Set();
            }
        }
    }

    public void Clear()
    {
        activeSlots = [];
        lock (gate)
        {
            if (disposed) return;
            targetPid = 0;
            targetStartTicks = 0;
            wakeEvent.Set();
        }
    }

    public void Dispose()
    {
        Thread? toJoin;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            stopRequested = true;
            activeSlots = [];
            targetPid = 0;
            targetStartTicks = 0;
            toJoin = workerThread;
            wakeEvent.Set();
        }
        if (toJoin is { IsAlive: true })
        {
            try { toJoin.Join(250); } catch { }
        }
        wakeEvent.Dispose();
    }

    internal bool TryGetSlotBytes((string Identity, string Field) key, ulong address, KeeperMode mode, out byte[] bytes)
    {
        var snap = activeSlots;
        for (int i = 0; i < snap.Length; i++)
        {
            var s = snap[i];
            if (s.Key == key && s.Address == address && s.Mode == mode && !s.GuardBroken)
            {
                lock (s.StateGate)
                    bytes = [.. s.TargetBytes];
                return true;
            }
        }
        bytes = [];
        return false;
    }

    internal static int CompareScalar(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b, string scalarType)
    {
        if (a.Length != b.Length) return 0;
        switch (scalarType)
        {
            case "Int32" when a.Length == 4:
                return BitConverter.ToInt32(a).CompareTo(BitConverter.ToInt32(b));
            case "UInt32" when a.Length == 4:
                return BitConverter.ToUInt32(a).CompareTo(BitConverter.ToUInt32(b));
            case "Int64" when a.Length == 8:
                return BitConverter.ToInt64(a).CompareTo(BitConverter.ToInt64(b));
            case "UInt64" when a.Length == 8:
                return BitConverter.ToUInt64(a).CompareTo(BitConverter.ToUInt64(b));
            case "Int16" when a.Length == 2:
                return BitConverter.ToInt16(a).CompareTo(BitConverter.ToInt16(b));
            case "UInt16" when a.Length == 2:
                return BitConverter.ToUInt16(a).CompareTo(BitConverter.ToUInt16(b));
            case "Byte" when a.Length == 1:
                return a[0].CompareTo(b[0]);
            case "SByte" when a.Length == 1:
                return unchecked((sbyte)a[0]).CompareTo(unchecked((sbyte)b[0]));
            case "Float32" when a.Length == 4:
            {
                float fa = BitConverter.ToSingle(a);
                float fb = BitConverter.ToSingle(b);
                if (!float.IsFinite(fa) || !float.IsFinite(fb)) return 0;
                return fa.CompareTo(fb);
            }
            case "Float64" when a.Length == 8:
            {
                double da = BitConverter.ToDouble(a);
                double db = BitConverter.ToDouble(b);
                if (!double.IsFinite(da) || !double.IsFinite(db)) return 0;
                return da.CompareTo(db);
            }
            default:
                return a.Length == 4
                    ? BitConverter.ToInt32(a).CompareTo(BitConverter.ToInt32(b))
                    : a.Length == 8 ? BitConverter.ToInt64(a).CompareTo(BitConverter.ToInt64(b)) : 0;
        }
    }

    internal static bool IsTypedZero(ReadOnlySpan<byte> bytes, string scalarType)
    {
        if (scalarType == "Float32" && bytes.Length == 4)
        {
            float v = BitConverter.ToSingle(bytes);
            return float.IsFinite(v) && v == 0f;
        }
        if (scalarType == "Float64" && bytes.Length == 8)
        {
            double v = BitConverter.ToDouble(bytes);
            return double.IsFinite(v) && v == 0d;
        }
        for (int i = 0; i < bytes.Length; i++)
            if (bytes[i] != 0) return false;
        return true;
    }

    internal static bool TryComputeGainAmplified(
        ReadOnlySpan<byte> previousBytes,
        ReadOnlySpan<byte> liveBytes,
        string scalarType,
        double multiplier,
        Span<byte> output)
    {
        if (previousBytes.Length != liveBytes.Length || output.Length < liveBytes.Length || !double.IsFinite(multiplier) || multiplier <= 1.0)
            return false;
        switch (scalarType)
        {
            case "Int32" when liveBytes.Length == 4:
            {
                int prev = BitConverter.ToInt32(previousBytes);
                int live = BitConverter.ToInt32(liveBytes);
                if (live <= prev) return false;
                double delta = (double)live - prev;
                double next = Math.Round(prev + delta * multiplier);
                if (!double.IsFinite(next)) return false;
                int clamped = (int)Math.Clamp(next, int.MinValue, int.MaxValue);
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            case "UInt32" when liveBytes.Length == 4:
            {
                uint prev = BitConverter.ToUInt32(previousBytes);
                uint live = BitConverter.ToUInt32(liveBytes);
                if (live <= prev) return false;
                double delta = (double)live - prev;
                double next = Math.Round(prev + delta * multiplier);
                if (!double.IsFinite(next)) return false;
                uint clamped = (uint)Math.Clamp(next, 0d, uint.MaxValue);
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            case "Int64" when liveBytes.Length == 8:
            {
                long prev = BitConverter.ToInt64(previousBytes);
                long live = BitConverter.ToInt64(liveBytes);
                if (live <= prev) return false;
                double delta = (double)live - prev;
                double next = Math.Round(prev + delta * multiplier);
                if (!double.IsFinite(next)) return false;
                long clamped = next >= long.MaxValue ? long.MaxValue : next <= long.MinValue ? long.MinValue : (long)next;
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            case "UInt64" when liveBytes.Length == 8:
            {
                ulong prev = BitConverter.ToUInt64(previousBytes);
                ulong live = BitConverter.ToUInt64(liveBytes);
                if (live <= prev) return false;
                double delta = (double)live - prev;
                double next = Math.Round(prev + delta * multiplier);
                if (!double.IsFinite(next)) return false;
                ulong clamped = next >= ulong.MaxValue ? ulong.MaxValue : next <= 0d ? 0UL : (ulong)next;
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            case "Float32" when liveBytes.Length == 4:
            {
                float prev = BitConverter.ToSingle(previousBytes);
                float live = BitConverter.ToSingle(liveBytes);
                if (!float.IsFinite(prev) || !float.IsFinite(live) || live <= prev) return false;
                double next = prev + ((double)live - prev) * multiplier;
                if (!double.IsFinite(next)) return false;
                float clamped = (float)Math.Clamp(next, -1e30, 1e30);
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            case "Float64" when liveBytes.Length == 8:
            {
                double prev = BitConverter.ToDouble(previousBytes);
                double live = BitConverter.ToDouble(liveBytes);
                if (!double.IsFinite(prev) || !double.IsFinite(live) || live <= prev) return false;
                double next = prev + (live - prev) * multiplier;
                if (!double.IsFinite(next)) return false;
                double clamped = Math.Clamp(next, -1e100, 1e100);
                if (clamped == live) return false;
                return BitConverter.TryWriteBytes(output, clamped);
            }
            default:
                return false;
        }
    }

    internal static bool TryEvaluateSlotAction(Slot slot, ReadOnlySpan<byte> liveBytes, Span<byte> writeOut, out bool commitWriteToTarget)
    {
        commitWriteToTarget = false;
        int len = slot.TargetBytes.Length;
        if (liveBytes.Length != len || writeOut.Length < len) return false;

        switch (slot.Mode)
        {
            case KeeperMode.ZeroClamp:
                if (IsTypedZero(liveBytes, slot.ScalarType)) return false;
                writeOut[..len].Clear();
                return true;

            case KeeperMode.NonDecreasing:
                lock (slot.StateGate)
                {
                    int cmp = CompareScalar(liveBytes, slot.TargetBytes, slot.ScalarType);
                    if (cmp > 0)
                    {
                        // Legitimate gain (heal / loot / ammo refill): ratchet floor upward, do not overwrite.
                        liveBytes.CopyTo(slot.TargetBytes);
                        return false;
                    }
                    if (cmp == 0) return false;
                    slot.TargetBytes.AsSpan().CopyTo(writeOut);
                    return true;
                }

            case KeeperMode.GainMultiplier:
                lock (slot.StateGate)
                {
                    int cmp = CompareScalar(liveBytes, slot.TargetBytes, slot.ScalarType);
                    if (cmp == 0) return false;
                    if (cmp < 0)
                    {
                        // Spending or damage: track new baseline without modifying value.
                        liveBytes.CopyTo(slot.TargetBytes);
                        return false;
                    }
                    if (!TryComputeGainAmplified(slot.TargetBytes, liveBytes, slot.ScalarType, slot.GainMultiplier, writeOut))
                    {
                        liveBytes.CopyTo(slot.TargetBytes);
                        return false;
                    }
                    commitWriteToTarget = true;
                    return true;
                }

            default:
                lock (slot.StateGate)
                {
                    if (liveBytes.SequenceEqual(slot.TargetBytes)) return false;
                    slot.TargetBytes.AsSpan().CopyTo(writeOut);
                    return true;
                }
        }
    }

    /// <summary>
    /// Deterministic single-step check &amp; guarded restore used by unit tests (and mirrored in the native loop).
    /// Returns true if bytes were written; marks <see cref="Slot.GuardBroken"/> and performs 0 writes if any guard fails.
    /// </summary>
    internal static bool TryRestoreSlotOnce(IMemorySource source, Slot slot)
    {
        if (slot.GuardBroken || !source.IsAlive || slot.Address < 0x10000UL || slot.TargetBytes.Length is < 1 or > 8)
            return false;

        int len = slot.TargetBytes.Length;
        var current = new byte[len];
        if (!source.Read(slot.Address, current, len))
        {
            slot.GuardBroken = true;
            return false;
        }
        var toWrite = new byte[len];
        if (!TryEvaluateSlotAction(slot, current, toWrite, out bool commitWriteToTarget))
            return false;

        foreach (var (gAddr, gExp) in slot.Guards)
        {
            if (gAddr < 0x10000UL || gExp.Length == 0)
            {
                slot.GuardBroken = true;
                return false;
            }
            var liveGuard = new byte[gExp.Length];
            if (!source.Read(gAddr, liveGuard, liveGuard.Length) || !liveGuard.AsSpan().SequenceEqual(gExp))
            {
                slot.GuardBroken = true;
                return false;
            }
        }

        if (!source.Write(slot.Address, toWrite))
            return false;

        if (commitWriteToTarget)
        {
            lock (slot.StateGate)
                toWrite.AsSpan().CopyTo(slot.TargetBytes);
        }
        Interlocked.Increment(ref slot.RestoreCount);
        return true;
    }

    void WorkerLoop()
    {
        IntPtr hProc = IntPtr.Zero;
        int openPid = 0;
        long openTicks = 0;
        bool timerBoosted = false;
        var valBuf = new byte[8];
        var writeBuf = new byte[8];
        var guardBuf = new byte[8];

        void CloseHandleSafe()
        {
            if (hProc != IntPtr.Zero)
            {
                CloseHandle(hProc);
                hProc = IntPtr.Zero;
            }
            openPid = 0;
            openTicks = 0;
        }

        void SetTimerResolution(bool highRes)
        {
            if (highRes == timerBoosted) return;
            if (!OperatingSystem.IsWindows()) return;
            try
            {
                if (highRes)
                {
                    if (TimeBeginPeriod(1u) == 0u) timerBoosted = true;
                }
                else
                {
                    TimeEndPeriod(1u);
                    timerBoosted = false;
                }
            }
            catch { }
        }

        try
        {
            while (!stopRequested)
            {
                Slot[] slots = activeSlots;
                int pid = targetPid;
                long ticks;
                lock (gate) ticks = targetStartTicks;

                if (slots.Length == 0 || pid <= 0)
                {
                    CloseHandleSafe();
                    SetTimerResolution(false);
                    wakeEvent.WaitOne(50);
                    continue;
                }

                if (hProc == IntPtr.Zero || openPid != pid || openTicks != ticks)
                {
                    CloseHandleSafe();
                    IntPtr opened = OpenProcess(ProcessVmRead | ProcessVmWrite | ProcessQueryLimitedInformation, false, pid);
                    if (opened == IntPtr.Zero)
                    {
                        SetTimerResolution(false);
                        wakeEvent.WaitOne(25);
                        continue;
                    }
                    if (ticks > 0 && !MatchesStartTicks(opened, ticks))
                    {
                        CloseHandle(opened);
                        SetTimerResolution(false);
                        wakeEvent.WaitOne(25);
                        continue;
                    }
                    hProc = opened;
                    openPid = pid;
                    openTicks = ticks;
                }

                if (!GetExitCodeProcess(hProc, out uint exitCode) || exitCode != StillActive)
                {
                    CloseHandleSafe();
                    SetTimerResolution(false);
                    activeSlots = [];
                    continue;
                }

                SetTimerResolution(true);
                bool anyRestored = false;
                bool anyActive = false;

                for (int i = 0; i < slots.Length; i++)
                {
                    Slot slot = slots[i];
                    if (slot.GuardBroken) continue;
                    int len = slot.TargetBytes.Length;
                    if (len is < 1 or > 8 || slot.Address < 0x10000UL) continue;
                    anyActive = true;

                    if (!ReadProcessMemory(hProc, (IntPtr)slot.Address, valBuf, (UIntPtr)len, out UIntPtr nRead)
                        || (int)nRead != len)
                    {
                        if (++slot.ConsecutiveGuardFailures >= MaxConsecutiveGuardFailures)
                            slot.GuardBroken = true;
                        continue;
                    }

                    if (!TryEvaluateSlotAction(slot, valBuf.AsSpan(0, len), writeBuf.AsSpan(0, len), out bool commitWriteToTarget))
                    {
                        slot.ConsecutiveGuardFailures = 0;
                        continue;
                    }

                    // Verify EVERY guard before writing — zero writes on any mismatch, latch permanent stop after 3 consecutive faults.
                    bool guardsOk = true;
                    var guards = slot.Guards;
                    for (int g = 0; g < guards.Length; g++)
                    {
                        var (gAddr, gExp) = guards[g];
                        int gLen = gExp.Length;
                        if (gAddr < 0x10000UL || gLen is < 1 or > 8) { guardsOk = false; break; }
                        if (!ReadProcessMemory(hProc, (IntPtr)gAddr, guardBuf, (UIntPtr)gLen, out UIntPtr gRead)
                            || (int)gRead != gLen)
                        {
                            guardsOk = false;
                            break;
                        }
                        for (int b = 0; b < gLen; b++)
                        {
                            if (guardBuf[b] != gExp[b]) { guardsOk = false; break; }
                        }
                        if (!guardsOk) break;
                    }
                    if (!guardsOk)
                    {
                        if (++slot.ConsecutiveGuardFailures >= MaxConsecutiveGuardFailures)
                            slot.GuardBroken = true;
                        continue;
                    }
                    slot.ConsecutiveGuardFailures = 0;

                    if (WriteProcessMemory(hProc, (IntPtr)slot.Address, writeBuf, (UIntPtr)len, out UIntPtr nWritten)
                        && (int)nWritten == len)
                    {
                        if (commitWriteToTarget)
                        {
                            lock (slot.StateGate)
                                writeBuf.AsSpan(0, len).CopyTo(slot.TargetBytes);
                        }
                        Interlocked.Increment(ref slot.RestoreCount);
                        anyRestored = true;
                    }
                }

                if (!anyActive)
                {
                    SetTimerResolution(false);
                    wakeEvent.WaitOne(20);
                }
                else if (anyRestored)
                {
                    // Under active burst fire / rapid damage: yield briefly (<0.2ms) instead of sleeping a full 1ms tick.
                    Thread.SpinWait(64);
                    Thread.Sleep(0);
                }
                else
                {
                    // With timeBeginPeriod(1), Thread.Sleep(1) wakes at <=1ms (1000 Hz) with minimal CPU overhead.
                    Thread.Sleep(1);
                }
            }
        }
        finally
        {
            CloseHandleSafe();
            SetTimerResolution(false);
        }
    }

    static bool MatchesStartTicks(IntPtr hProc, long expectedTicks)
    {
        if (!GetProcessTimes(hProc, out long creationFileTime, out _, out _, out _))
            return false;
        if (creationFileTime < 0 || creationFileTime > 2650467743999999999L)
            return false;
        return DateTime.FromFileTimeUtc(creationFileTime).Ticks == expectedTicks;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetExitCodeProcess(IntPtr hProcess, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool ReadProcessMemory(IntPtr hProcess, IntPtr baseAddress, [Out] byte[] buffer, UIntPtr size, out UIntPtr bytesRead);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr baseAddress, byte[] buffer, UIntPtr size, out UIntPtr bytesWritten);

    [DllImport("winmm.dll", EntryPoint = "timeBeginPeriod")]
    static extern uint TimeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll", EntryPoint = "timeEndPeriod")]
    static extern uint TimeEndPeriod(uint uPeriod);
}
