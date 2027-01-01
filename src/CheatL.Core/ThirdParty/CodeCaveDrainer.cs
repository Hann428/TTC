// SPDX-License-Identifier: GPL-3.0-or-later
using System.Runtime.InteropServices;

namespace CheatL.Core.ThirdParty;

/// <summary>
/// Safe code-cave reclamation helper. After restoring original hook bytes and flushing the instruction cache,
/// waits a brief grace period and verifies via TH32CS_SNAPTHREAD + GetThreadContext that no thread in the target
/// process still has RIP inside [caveAddr, caveAddr + caveSize). If any thread remains inside or cannot be inspected,
/// deliberately safe-leaks the cave rather than risking a target-process UAF crash.
/// </summary>
public static class CodeCaveDrainer
{
    public enum DrainCheckOutcome
    {
        Clear = 0,
        ThreadInsideCave = 1,
        Uninspectable = 2
    }

    const uint TH32CS_SNAPTHREAD = 0x00000004u;
    const uint THREAD_SUSPEND_RESUME = 0x0002u;
    const uint THREAD_GET_CONTEXT = 0x0008u;
    const uint THREAD_QUERY_LIMITED_INFORMATION = 0x0800u;
    const uint STILL_ACTIVE = 259u;
    const uint ERROR_NO_MORE_ITEMS = 18u;
    const uint ERROR_INVALID_PARAMETER = 87u;
    const uint MEM_RELEASE = 0x8000u;
    const uint CONTEXT_AMD64_CONTROL = 0x00100001u;
    const int Context64Size = 1232;
    const int ContextFlagsOffset = 0x30;
    const int ContextRipOffset = 0xF8;

    public static bool IsRipInRange(ulong rip, ulong caveAddress, uint caveSize)
    {
        if (caveAddress == 0 || caveSize == 0) return false;
        if (rip < caveAddress) return false;
        return (rip - caveAddress) < caveSize;
    }

    public static bool TryDrainAndFreeCave(nint hProc, int targetPid, ulong caveAddress, uint caveSize = 4096u)
    {
        if (caveAddress == 0) return true;
        uint effectiveSize = caveSize == 0 ? 4096u : caveSize;
        if (hProc == 0 || targetPid <= 0 || !OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return false;
        if (GetProcessId(hProc) != (uint)targetPid)
            return false;
        // Fail closed on 32-bit WOW64 targets: 64-bit CONTEXT.Rip cannot prove a 32-bit thread has exited the cave.
        if (!IsWow64Process(hProc, out bool isWow64) || isWow64)
            return false;

        return DrainAndFreeCaveCore(
            caveAddress,
            effectiveSize,
            (addr, sz) => InspectTargetThreads(targetPid, addr, sz),
            addr => VirtualFreeEx(hProc, (nuint)addr, 0, MEM_RELEASE),
            Thread.Sleep);
    }

    internal static bool DrainAndFreeCaveCore(
        ulong caveAddress,
        uint caveSize,
        Func<ulong, uint, DrainCheckOutcome> inspector,
        Action<ulong> freeAction,
        Action<int> sleepAction,
        int maxAttempts = 5) =>
        DrainAndFreeCaveCore(caveAddress, caveSize, inspector, addr => { freeAction(addr); return true; }, sleepAction, maxAttempts);

    public static bool DrainAndFreeCaveCore(
        ulong caveAddress,
        uint caveSize,
        Func<ulong, uint, DrainCheckOutcome> inspector,
        Func<ulong, bool> freeAction,
        Action<int> sleepAction,
        int maxAttempts = 5)
    {
        if (caveAddress == 0) return true;
        uint effectiveSize = caveSize == 0 ? 4096u : caveSize;
        int attempts = Math.Clamp(maxAttempts, 1, 20);

        // Initial grace wait so threads that entered the trampoline right before hook restoration exit naturally.
        sleepAction(20);
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            var outcome = inspector(caveAddress, effectiveSize);
            if (outcome == DrainCheckOutcome.Clear)
            {
                return freeAction(caveAddress);
            }
            if (attempt + 1 < attempts)
                sleepAction(15);
        }
        // Safe leak: keep the 4 KiB cave mapped rather than unmapping code under a live or uninspectable thread.
        return false;
    }

    static DrainCheckOutcome InspectTargetThreads(int targetPid, ulong caveAddress, uint caveSize)
    {
        nint snap = CreateToolhelp32Snapshot(TH32CS_SNAPTHREAD, 0);
        if (snap == 0 || snap == (nint)(-1))
            return DrainCheckOutcome.Uninspectable;

        nint rawCtx = 0;
        try
        {
            rawCtx = Marshal.AllocHGlobal(Context64Size + 16);
            nint alignedCtx = (nint)(((ulong)rawCtx + 15UL) & ~15UL);
            byte[] zeroCtx = new byte[Context64Size];
            uint selfTid = targetPid == Environment.ProcessId ? GetCurrentThreadId() : 0u;
            var te = new THREADENTRY32 { dwSize = (uint)Marshal.SizeOf<THREADENTRY32>() };
            if (!Thread32First(snap, ref te))
                return DrainCheckOutcome.Uninspectable;

            bool nextOk;
            do
            {
                if (te.th32OwnerProcessID != (uint)targetPid) continue;
                if (selfTid != 0 && te.th32ThreadID == selfTid) continue;

                nint hThread = OpenThread(THREAD_GET_CONTEXT | THREAD_SUSPEND_RESUME | THREAD_QUERY_LIMITED_INFORMATION, false, te.th32ThreadID);
                if (hThread == 0)
                {
                    // ERROR_INVALID_PARAMETER (87) means the thread already exited between snapshot and OpenThread.
                    if ((uint)Marshal.GetLastWin32Error() == ERROR_INVALID_PARAMETER)
                        continue;
                    return DrainCheckOutcome.Uninspectable;
                }

                try
                {
                    // Guard against TID recycling between snapshot and OpenThread so we never suspend another process's thread.
                    uint ownerPid = GetProcessIdOfThread(hThread);
                    if (ownerPid != (uint)targetPid)
                        continue;
                    if (GetExitCodeThread(hThread, out uint exitCode) && exitCode != STILL_ACTIVE)
                        continue;

                    uint prevSuspend = SuspendThread(hThread);
                    if (prevSuspend == uint.MaxValue)
                    {
                        if (GetExitCodeThread(hThread, out uint ec2) && ec2 != STILL_ACTIVE)
                            continue;
                        return DrainCheckOutcome.Uninspectable;
                    }
                    try
                    {
                        Marshal.Copy(zeroCtx, 0, alignedCtx, Context64Size);
                        Marshal.WriteInt32(alignedCtx, ContextFlagsOffset, unchecked((int)CONTEXT_AMD64_CONTROL));
                        if (!GetThreadContext(hThread, alignedCtx))
                        {
                            if (GetExitCodeThread(hThread, out uint ec3) && ec3 != STILL_ACTIVE)
                                continue;
                            return DrainCheckOutcome.Uninspectable;
                        }
                        ulong rip = unchecked((ulong)Marshal.ReadInt64(alignedCtx, ContextRipOffset));
                        if (IsRipInRange(rip, caveAddress, caveSize))
                            return DrainCheckOutcome.ThreadInsideCave;
                    }
                    finally
                    {
                        if (ResumeThread(hThread) == uint.MaxValue)
                            ResumeThread(hThread);
                    }
                }
                finally
                {
                    CloseHandle(hThread);
                }
            } while (nextOk = Thread32Next(snap, ref te));

            if (!nextOk && (uint)Marshal.GetLastWin32Error() != ERROR_NO_MORE_ITEMS)
                return DrainCheckOutcome.Uninspectable;
            return DrainCheckOutcome.Clear;
        }
        finally
        {
            if (rawCtx != 0) Marshal.FreeHGlobal(rawCtx);
            CloseHandle(snap);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct THREADENTRY32
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ThreadID;
        public uint th32OwnerProcessID;
        public int tpBasePri;
        public int tpDeltaPri;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool Thread32First(nint hSnapshot, ref THREADENTRY32 lpte);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool Thread32Next(nint hSnapshot, ref THREADENTRY32 lpte);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint OpenThread(uint dwDesiredAccess, bool bInheritHandle, uint dwThreadId);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint SuspendThread(nint hThread);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint ResumeThread(nint hThread);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetThreadContext(nint hThread, nint lpContext);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeThread(nint hThread, out uint lpExitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(nint handle);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFreeEx(nint process, nuint address, nuint size, uint freeType);
    [DllImport("kernel32.dll")]
    static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetProcessId(nint hProcess);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint GetProcessIdOfThread(nint hThread);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsWow64Process(nint hProcess, out bool wow64Process);
}
