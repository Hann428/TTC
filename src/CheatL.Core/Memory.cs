using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CheatL.Core;

public record MemoryRegion(ulong Address, int Length);
public record ModuleInfo(string Name, string Path, ulong Address, int Length);
public interface IMemorySource : IDisposable
{
    int ProcessId { get; }
    long StartTicks { get; }
    string ExecutablePath { get; }
    bool IsAlive { get; }
    IEnumerable<MemoryRegion> Regions();
    IReadOnlyList<ModuleInfo> Modules { get; }
    bool Read(ulong address, byte[] buffer, int count);
    bool Write(ulong address, byte[] bytes);
}

public sealed class NativeMemorySource : IMemorySource
{
    const uint ReadAccess = 0x0400 | 0x0010;
    const uint Synchronize = 0x00100000;
    const uint WaitTimeout = 0x00000102;
    const uint StillActive = 259;
    readonly Process process;
    readonly SafeProcessHandle reader;
    readonly bool waitOnReader;
    readonly ulong addressLimit;
    internal const ulong Wow64AddressLimit = 1UL << 32;
    const ulong NativeAddressLimit = 1UL << 47;
    SafeProcessHandle? writer;
    int disposed;
    public int ProcessId { get; }
    public long StartTicks { get; }
    public string ExecutablePath { get; }
    public IReadOnlyList<ModuleInfo> Modules { get; }
    public bool IsAlive
    {
        get
        {
            if (Volatile.Read(ref disposed) != 0) return false;
            try
            {
                if (!GetExitCodeProcess(reader, out uint code) || code != StillActive)
                    return false;
                if (!waitOnReader)
                    return !process.HasExited;
                // Windows may publish the exit code before signaling the process.
                // 259 can also be a process exit code, so confirm it with a zero-time wait.
                return WaitForSingleObject(reader, 0) == WaitTimeout;
            }
            catch { return false; }
        }
    }

    public NativeMemorySource(int pid)
    {
        // The shipping reader uses the native 64-bit MEMORY_BASIC_INFORMATION layout.
        if (!Environment.Is64BitProcess)
            throw new PlatformNotSupportedException("请使用 64 位主程序读取目标。");
        ProcessId = pid;
        process = Process.GetProcessById(pid);
        reader = OpenProcess(ReadAccess | Synchronize, false, pid);
        waitOnReader = !reader.IsInvalid;
        if (!waitOnReader)
        {
            reader.Dispose();
            reader = OpenProcess(ReadAccess, false, pid);
        }
        if (reader.IsInvalid) { reader.Dispose(); process.Dispose(); throw new Win32Exception(Marshal.GetLastWin32Error(), "无法读取该进程；请检查进程权限。"); }
        try
        {
            // Prevent PID-reuse TOCTOU between OpenProcess(reader) and Process.GetProcessById(pid)'s lazy handle.
            if (!CompareObjectHandles(reader, process.SafeHandle))
                throw new InvalidOperationException("目标进程在连接瞬间已退出或被复用，请重新连接。");
            if (GetProcessTimes(reader, out long creationFileTime, out _, out _, out _) && creationFileTime > 0)
                StartTicks = DateTime.FromFileTimeUtc(creationFileTime).Ticks;
            else
                StartTicks = process.StartTime.ToUniversalTime().Ticks;
            ExecutablePath = process.MainModule?.FileName ?? "";
            var modules = new List<ModuleInfo>();
            if (!IsWow64Process(reader, out bool wow64))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法确认目标地址宽度。");
            IsWow64 = wow64;
            addressLimit = wow64 ? Wow64AddressLimit : NativeAddressLimit;
            var systemPaths = wow64 ? new Wow64SystemModulePaths(reader) : null;
            foreach (ProcessModule m in process.Modules)
                modules.Add(new(m.ModuleName, systemPaths?.Resolve(m) ?? m.FileName, (ulong)m.BaseAddress.ToInt64(), m.ModuleMemorySize));
            Modules = modules;
        }
        catch { reader.Dispose(); process.Dispose(); throw; }
    }

    public bool IsWow64 { get; }
    public int PointerSize => IsWow64 ? 4 : 8;

    public IEnumerable<MemoryRegion> Regions() => Regions(false);
    public IEnumerable<MemoryRegion> Regions(bool includeImages) => EnumerateRegions(includeImages, null);

    /// <summary>
    /// Enumerates committed private read-write heap regions (MEM_PRIVATE + PAGE_READWRITE),
    /// coalesced into contiguous chunks up to <paramref name="maxChunkBytes"/>, skipping mapped
    /// asset/VRAM regions and image sections for fast runtime heap discovery (e.g. embedded Lua VMs).
    /// </summary>
    public IEnumerable<MemoryRegion> PrivateWritableRegions(int maxChunkBytes = 4 * 1024 * 1024)
    {
        ulong cursor = 0;
        ulong runStart = 0;
        long runLen = 0;
        while (cursor < addressLimit && IsAlive)
        {
            MemoryInfo info;
            try
            {
                if (VirtualQueryEx(reader, (nuint)cursor, out info, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0) break;
            }
            catch (ObjectDisposedException) { break; }
            if (!TryRegionEnd(cursor, info.BaseAddress, info.RegionSize, addressLimit, out ulong end)) break;

            bool include = info.State == 0x1000 && info.Type == 0x20000 && info.Protect == 0x04
                && (end - cursor) <= 128UL * 1024 * 1024;
            if (include)
            {
                ulong spanStart = cursor;
                long spanLen = (long)(end - cursor);
                if (runLen > 0 && runStart + (ulong)runLen == spanStart && runLen + spanLen <= maxChunkBytes)
                {
                    runLen += spanLen;
                }
                else
                {
                    if (runLen > 0)
                    {
                        yield return new MemoryRegion(runStart, (int)runLen);
                        runLen = 0;
                    }
                    while (spanLen > maxChunkBytes)
                    {
                        yield return new MemoryRegion(spanStart, maxChunkBytes);
                        spanStart += (ulong)maxChunkBytes;
                        spanLen -= maxChunkBytes;
                    }
                    runStart = spanStart;
                    runLen = spanLen;
                }
            }
            else if (runLen > 0)
            {
                yield return new MemoryRegion(runStart, (int)runLen);
                runLen = 0;
            }
            cursor = end;
        }
        if (runLen > 0)
            yield return new MemoryRegion(runStart, (int)runLen);
    }

    internal IEnumerable<MemoryRegion> RegionsWithMainExecutable() =>
        EnumerateRegions(false, Modules.FirstOrDefault() is { } m ? [m] : []);

    /// <summary>
    /// Enumerates cached writable <c>MEM_PRIVATE</c> heap (<c>PAGE_READWRITE</c> only, excluding
    /// write-combined/uncached GPU mappings) plus writable sections of the game's own loaded images,
    /// coalesced into contiguous chunks up to <paramref name="maxChunkBytes"/>.
    /// Avoids DX12/Vulkan <c>MEM_MAPPED</c> VRAM stalls during full-process grouped struct scans.
    /// </summary>
    internal List<MemoryRegion> FastPrivateAndGameImageWritableRegions(int maxChunkBytes = 2 * 1024 * 1024)
    {
        string? gameDir = string.IsNullOrWhiteSpace(ExecutablePath) ? null : Path.GetDirectoryName(ExecutablePath);
        string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
        var gameMods = new List<ModuleInfo>();
        for (int i = 0; i < Modules.Count; i++)
        {
            var m = Modules[i];
            if (i == 0 || (prefix.Length > 0 && !string.IsNullOrWhiteSpace(m.Path)
                && m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                gameMods.Add(m);
        }

        var result = new List<MemoryRegion>(512);
        ulong cursor = 0;
        ulong runStart = 0;
        ulong runLength = 0;

        void FlushRun()
        {
            while (runLength > 0)
            {
                int take = (int)Math.Min((ulong)maxChunkBytes, runLength);
                result.Add(new MemoryRegion(runStart, take));
                runStart += (ulong)take;
                runLength -= (ulong)take;
            }
        }

        while (cursor < addressLimit && IsAlive)
        {
            MemoryInfo info;
            try
            {
                if (VirtualQueryEx(reader, (nuint)cursor, out info, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0)
                    break;
            }
            catch (ObjectDisposedException) { break; }
            if (!TryRegionEnd(cursor, info.BaseAddress, info.RegionSize, addressLimit, out ulong end))
                break;

            bool cachedRw = info.State == 0x1000 && (info.Protect == 0x04 || info.Protect == 0x08);
            bool include = false;
            if (cachedRw)
            {
                if (info.Type == 0x20000) // MEM_PRIVATE heap (skip > 256 MiB sparse arenas)
                {
                    include = info.Protect == 0x04 && (end - cursor) <= 256UL * 1024 * 1024;
                }
                else if (info.Type == 0x1000000) // Game-directory MEM_IMAGE writable (.data/.bss)
                {
                    for (int i = 0; i < gameMods.Count; i++)
                    {
                        var m = gameMods[i];
                        if (m.Length > 0 && info.BaseAddress >= m.Address && info.BaseAddress - m.Address < (ulong)m.Length)
                        {
                            include = true;
                            break;
                        }
                    }
                }
            }

            if (include)
            {
                ulong span = end - cursor;
                if (runLength > 0 && runStart + runLength == cursor && runLength + span <= (ulong)maxChunkBytes)
                {
                    runLength += span;
                }
                else
                {
                    FlushRun();
                    runStart = cursor;
                    runLength = span;
                }
            }
            else if (runLength > 0)
            {
                FlushRun();
            }
            cursor = end;
        }
        FlushRun();
        return result;
    }

    internal IEnumerable<MemoryRegion> RegionsWithGameModules()
    {
        string? gameDir = string.IsNullOrWhiteSpace(ExecutablePath) ? null : Path.GetDirectoryName(ExecutablePath);
        string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
        var mods = new List<ModuleInfo>();
        for (int i = 0; i < Modules.Count; i++)
        {
            var m = Modules[i];
            if (i == 0 || (prefix.Length > 0 && !string.IsNullOrWhiteSpace(m.Path)
                && m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                mods.Add(m);
        }
        return EnumerateRegions(false, mods);
    }

    /// <summary>
    /// Enumerates ALL readable committed pages (including PAGE_READONLY .rdata and PAGE_EXECUTE_READ .text)
    /// across private memory, bounded mapped memory, and game-directory executable/DLL images, coalesced
    /// into contiguous chunks up to <paramref name="maxChunkBytes"/> so AOB &amp; string scans hit code/rdata
    /// without missing patterns at 64 KiB slice boundaries.
    /// </summary>
    internal IEnumerable<MemoryRegion> ReadableRegionsForPatternScan(int maxChunkBytes = 2 * 1024 * 1024)
    {
        string? gameDir = string.IsNullOrWhiteSpace(ExecutablePath) ? null : Path.GetDirectoryName(ExecutablePath);
        string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
        var mods = new List<ModuleInfo>();
        for (int i = 0; i < Modules.Count; i++)
        {
            var m = Modules[i];
            if (i == 0 || (prefix.Length > 0 && !string.IsNullOrWhiteSpace(m.Path)
                && m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                mods.Add(m);
        }

        ulong cursor = 0;
        ulong runStart = 0;
        long runLen = 0;
        while (cursor < addressLimit && IsAlive)
        {
            MemoryInfo info;
            try
            {
                if (VirtualQueryEx(reader, (nuint)cursor, out info, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0) break;
            }
            catch (ObjectDisposedException) { break; }
            if (!TryRegionEnd(cursor, info.BaseAddress, info.RegionSize, addressLimit, out ulong end)) break;

            bool readable = info.State == 0x1000
                && (info.Protect & 0x101) == 0 // skip PAGE_NOACCESS (0x01) & PAGE_GUARD (0x100)
                && (info.Protect & 0xEE) != 0; // RO(0x02), RW(0x04), WC(0x08), RX(0x20), RWX(0x40), EWC(0x80)
            bool include = false;
            if (readable)
            {
                if (info.Type == 0x20000) // MEM_PRIVATE
                {
                    include = true;
                }
                else if (info.Type == 0x40000) // MEM_MAPPED (bounded to skip huge GPU/VRAM mappings)
                {
                    include = (end - cursor) <= 64UL * 1024 * 1024;
                }
                else if (info.Type == 0x1000000 && mods.Count > 0) // MEM_IMAGE in game directory / main exe
                {
                    for (int i = 0; i < mods.Count; i++)
                    {
                        var m = mods[i];
                        if (m.Length > 0 && info.BaseAddress >= m.Address && info.BaseAddress - m.Address < (ulong)m.Length)
                        {
                            include = true;
                            break;
                        }
                    }
                }
            }

            if (include)
            {
                ulong spanStart = cursor;
                long spanLen = (long)(end - cursor);
                if (runLen > 0 && runStart + (ulong)runLen == spanStart && runLen + spanLen <= maxChunkBytes)
                {
                    runLen += spanLen;
                }
                else
                {
                    if (runLen > 0)
                    {
                        yield return new MemoryRegion(runStart, (int)runLen);
                        runLen = 0;
                    }
                    while (spanLen > maxChunkBytes)
                    {
                        yield return new MemoryRegion(spanStart, maxChunkBytes);
                        spanStart += (ulong)maxChunkBytes;
                        spanLen -= maxChunkBytes;
                    }
                    runStart = spanStart;
                    runLen = spanLen;
                }
            }
            else if (runLen > 0)
            {
                yield return new MemoryRegion(runStart, (int)runLen);
                runLen = 0;
            }
            cursor = end;
        }
        if (runLen > 0)
            yield return new MemoryRegion(runStart, (int)runLen);
    }

    /// <summary>
    /// Enumerates writable committed regions coalesced into large contiguous chunks (default 2 MiB)
    /// for CE-class multi-threaded exact scanning. Includes all MEM_PRIVATE, game-directory MEM_IMAGE
    /// writable sections, and bounded MEM_MAPPED buffers (skipping system DLL images and huge VRAM maps).
    /// </summary>
    internal List<MemoryRegion> FastExactRegions(int maxChunkBytes = 2 * 1024 * 1024)
    {
        const ulong MaxMappedRegionBytes = 64UL * 1024 * 1024;
        string? gameDir = string.IsNullOrWhiteSpace(ExecutablePath) ? null : Path.GetDirectoryName(ExecutablePath);
        string prefix = string.IsNullOrWhiteSpace(gameDir) ? "" : Path.TrimEndingDirectorySeparator(gameDir) + Path.DirectorySeparatorChar;
        var gameMods = new List<ModuleInfo>();
        for (int i = 0; i < Modules.Count; i++)
        {
            var m = Modules[i];
            if (i == 0 || (prefix.Length > 0 && !string.IsNullOrWhiteSpace(m.Path)
                && m.Path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)))
                gameMods.Add(m);
        }

        var result = new List<MemoryRegion>(512);
        ulong cursor = 0;
        ulong runStart = 0;
        ulong runLength = 0;

        void FlushRun()
        {
            while (runLength > 0)
            {
                int take = (int)Math.Min((ulong)maxChunkBytes, runLength);
                result.Add(new MemoryRegion(runStart, take));
                runStart += (ulong)take;
                runLength -= (ulong)take;
            }
        }

        while (cursor < addressLimit && IsAlive)
        {
            MemoryInfo info;
            try
            {
                if (VirtualQueryEx(reader, (nuint)cursor, out info, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0)
                    break;
            }
            catch (ObjectDisposedException) { break; }
            if (!TryRegionEnd(cursor, info.BaseAddress, info.RegionSize, addressLimit, out ulong end))
                break;

            bool writable = info.State == 0x1000 && (info.Protect & 0x101) == 0 && (info.Protect & 0xCC) != 0;
            bool include = false;
            if (writable)
            {
                if (info.Type == 0x20000) // MEM_PRIVATE
                {
                    include = true;
                }
                else if (info.Type == 0x40000) // MEM_MAPPED
                {
                    include = info.RegionSize <= MaxMappedRegionBytes;
                }
                else if (info.Type == 0x1000000) // MEM_IMAGE
                {
                    for (int i = 0; i < gameMods.Count; i++)
                    {
                        var m = gameMods[i];
                        if (m.Length > 0 && info.BaseAddress >= m.Address && info.BaseAddress - m.Address < (ulong)m.Length)
                        {
                            include = true;
                            break;
                        }
                    }
                }
            }

            if (include)
            {
                ulong span = end - cursor;
                if (runLength > 0 && runStart + runLength == cursor && runLength + span <= (ulong)maxChunkBytes)
                {
                    runLength += span;
                }
                else
                {
                    FlushRun();
                    runStart = cursor;
                    runLength = span;
                }
            }
            else if (runLength > 0)
            {
                FlushRun();
            }

            cursor = end;
        }
        FlushRun();
        return result;
    }

    internal static bool FitsAddressRange(ulong address, int count, ulong limit) =>
        count > 0 && address < limit && (ulong)count <= limit - address;

    internal static bool TryRegionEnd(ulong cursor, ulong start, ulong length, ulong limit, out ulong end)
    {
        end = 0;
        if (start > cursor || cursor >= limit || length > ulong.MaxValue - start) return false;
        end = start + Math.Min(length, limit - start);
        return end > cursor;
    }

    IEnumerable<MemoryRegion> EnumerateRegions(bool includeImages, IReadOnlyList<ModuleInfo>? includedModules)
    {
        ulong cursor = 0;
        while (cursor < addressLimit && IsAlive)
        {
            MemoryInfo info;
            try
            {
                if (VirtualQueryEx(reader, (nuint)cursor, out info, (nuint)Marshal.SizeOf<MemoryInfo>()) == 0) yield break;
            }
            catch (ObjectDisposedException) { yield break; }
            if (!TryRegionEnd(cursor, info.BaseAddress, info.RegionSize, addressLimit, out ulong end)) yield break;
            bool inAllowedMod = false;
            if (!includeImages && info.Type == 0x1000000 && includedModules is { Count: > 0 })
            {
                for (int i = 0; i < includedModules.Count; i++)
                {
                    var m = includedModules[i];
                    if (m.Length > 0 && info.BaseAddress >= m.Address && info.BaseAddress - m.Address < (ulong)m.Length)
                    {
                        inAllowedMod = true;
                        break;
                    }
                }
            }
            if (info.State == 0x1000 && (info.Protect & 0x101) == 0 && (info.Protect & 0xCC) != 0
                && (includeImages || info.Type != 0x1000000 || inAllowedMod))
            {
                for (ulong start = cursor; start < end; start += 65536)
                    yield return new(start, (int)Math.Min(65536UL, end - start));
            }
            cursor = end;
        }
    }

    public bool Read(ulong address, byte[] buffer, int count)
    {
        if (Volatile.Read(ref disposed) != 0 || count > buffer.Length || !FitsAddressRange(address, count, addressLimit) || !IsAlive)
            return false;
        try
        {
            return ReadProcessMemory(reader, (nuint)address, buffer, (nuint)count, out var read) && read == (nuint)count;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public bool Write(ulong address, byte[] bytes)
    {
        if (Volatile.Read(ref disposed) != 0 || bytes.Length is not (1 or 2 or 4 or 8)
            || !FitsAddressRange(address, bytes.Length, addressLimit) || !IsAlive)
            return false;
        // Request write access only after an explicit user write action, bound to the original process lifetime.
        try
        {
            var handle = Volatile.Read(ref writer);
            if (handle is null)
            {
                var opened = OpenProcess(0x0020 | 0x0008, false, ProcessId);
                bool published = false;
                try
                {
                    if (opened.IsInvalid || !CompareObjectHandles(reader, opened))
                        return false;
                    handle = Interlocked.CompareExchange(ref writer, opened, null) ?? opened;
                    published = ReferenceEquals(handle, opened);
                }
                finally
                {
                    if (!published) opened.Dispose();
                }
                if (Volatile.Read(ref disposed) != 0)
                {
                    Interlocked.Exchange(ref writer, null)?.Dispose();
                    return false;
                }
            }
            if (Volatile.Read(ref disposed) != 0 || handle.IsClosed)
                return false;
            return WriteProcessMemory(handle, (nuint)address, bytes, (nuint)bytes.Length, out var written)
                && written == (nuint)bytes.Length;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        Interlocked.Exchange(ref writer, null)?.Dispose();
        reader.Dispose();
        process.Dispose();
    }

    internal static string Wow64MappedPath(string backing, string drive, string? device)
    {
        if (!backing.StartsWith(@"\Device\", StringComparison.OrdinalIgnoreCase)) return "";
        return !string.IsNullOrEmpty(device) && backing.Length > device.Length
            && backing[device.Length] == '\\' && backing.StartsWith(device, StringComparison.OrdinalIgnoreCase)
            ? drive + backing[device.Length..] : @"\\?\GLOBALROOT" + backing;
    }

    sealed class Wow64SystemModulePaths
    {
        readonly SafeProcessHandle process;
        readonly StringBuilder buffer = new(32768);
        readonly string systemPrefix = Path.TrimEndingDirectorySeparator(Environment.SystemDirectory) + Path.DirectorySeparatorChar;
        readonly string drive;
        readonly string? device;

        public Wow64SystemModulePaths(SafeProcessHandle process)
        {
            this.process = process;
            drive = Path.GetPathRoot(systemPrefix)!.TrimEnd(Path.DirectorySeparatorChar);
            if (QueryDosDevice(drive, buffer, (uint)buffer.Capacity) != 0)
                device = buffer.ToString();
        }

        public string Resolve(ProcessModule module)
        {
            string path = module.FileName;
            // Opening a WOW64 loader path under System32 from this process can open the native DLL.
            if (!path.StartsWith(systemPrefix, StringComparison.OrdinalIgnoreCase)) return path;
            buffer.Clear();
            uint length = GetMappedFileName(process, module.BaseAddress, buffer, (uint)buffer.Capacity);
            if (length == 0 || length >= buffer.Capacity - 1) return "";
            string mapped = Wow64MappedPath(buffer.ToString(), drive, device);
            // Keep the module names and addresses usable if its backing file cannot be reopened.
            return File.Exists(mapped) ? mapped : "";
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryInfo
    {
        public ulong BaseAddress, AllocationBase;
        public uint AllocationProtect, Alignment;
        public ulong RegionSize;
        public uint State, Protect, Type, Alignment2;
    }
    [DllImport("kernel32.dll", SetLastError=true)] static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", SetLastError=true)] static extern uint WaitForSingleObject(SafeProcessHandle handle, uint milliseconds);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool GetExitCodeProcess(SafeProcessHandle handle, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetProcessTimes(SafeProcessHandle handle, out long creationTime, out long exitTime, out long kernelTime, out long userTime);
    [DllImport("kernelbase.dll", SetLastError = true)]
    static extern bool CompareObjectHandles(SafeProcessHandle first, SafeProcessHandle second);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool IsWow64Process(SafeProcessHandle process, [MarshalAs(UnmanagedType.Bool)] out bool wow64);
    [DllImport("kernel32.dll", EntryPoint = "QueryDosDeviceW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint QueryDosDevice(string device, StringBuilder path, uint capacity);
    [DllImport("psapi.dll", EntryPoint = "GetMappedFileNameW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern uint GetMappedFileName(SafeProcessHandle process, nint address, StringBuilder path, uint capacity);
    [DllImport("kernel32.dll", SetLastError=true)] static extern nuint VirtualQueryEx(SafeProcessHandle process, nuint address, out MemoryInfo info, nuint length);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool ReadProcessMemory(SafeProcessHandle process, nuint address, [Out] byte[] buffer, nuint size, out nuint read);
    [DllImport("kernel32.dll", SetLastError=true)] static extern bool WriteProcessMemory(SafeProcessHandle process, nuint address, byte[] buffer, nuint size, out nuint written);
}

public static class EngineDetector
{
    const string UnityPlayerModule = "UnityPlayer.dll";
    static readonly string[] MonoRuntimeModules =
        ["mono.dll", "mono-2.0.dll", "mono-2.0-bdwgc.dll", "mono-2.0-boehm.dll", "mono-2.0-sgen.dll"];
    const int LegacyDataBudget = 16 * 1048576;
    const int MaximumBannerLength = 192;
    const int LegacyResourceBudget = 1024 * 1024;
    const uint ResourceDirectoryFlag = 1u << 31;
    const string StableRevision = @"\.stable\.[A-Za-z0-9_.-]{1,64}";
    static readonly Regex UnityProductVersion = new(
        @"\A(?<version>[0-9]{1,4}\.[0-9]{1,4}\.[0-9]{1,4}[abcfpx][0-9]{1,4}(?:-[A-Za-z0-9_.-]{1,32})?)(?: \([0-9a-fA-F]{7,40}\))?\z",
        RegexOptions.CultureInvariant);
    static readonly Regex LegacyGodotHelp = new(
        @"\A(?:Godot Engine v(?<version>1\.[0-9]{1,2})" + StableRevision
        + @" \(c\) 2008-2015 Juan Linietsky, Ariel Manzur\.\n|Godot Engine v(?<version>2\.[0-9]{1,2}(?:\.[0-9]{1,3})?)"
        + StableRevision + @"(?: - https://godotengine\.org| \(c\) 2008-201[67] Juan Linietsky, Ariel Manzur\.)\n)\z",
        RegexOptions.CultureInvariant);
    static readonly Regex LegacyGodotCopyright = new(
        @"\ACopyright \(c\) 2007-(?:201[5-9]|20[2-9][0-9]) Juan Linietsky, Ariel Manzur\z", RegexOptions.CultureInvariant);
    static readonly Regex LegacyGodotResourceRevision = new(
        @"\A(?:""[A-Za-z0-9_-]{1,64}""?|[A-Za-z0-9_-]{1,64})\z", RegexOptions.CultureInvariant);

    public static string Detect(string executablePath, IEnumerable<string> modules)
    {
        var names = modules.ToLookup(Path.GetFileName, StringComparer.OrdinalIgnoreCase);
        var dir = Path.GetDirectoryName(executablePath) ?? "";
        if (names.Contains(UnityPlayerModule))
        {
            string runtime = names.Contains("GameAssembly.dll") ? " / IL2CPP"
                : MonoRuntimeModules.Any(names.Contains) ? " / Mono" : "";
            if (names[UnityPlayerModule].Take(2).ToArray() is [var module]
                && Path.IsPathFullyQualified(module) && ReadUnityProductVersion(module) is { } unityVersion)
                return $"Unity{runtime} {unityVersion}（UnityPlayer.dll 产品版本 · {(runtime.Length == 0 ? "运行时未确定" : "运行时模块证据")}）";
            return runtime.Length == 0 ? "Unity（运行时未确定）" : $"Unity{runtime}（模块证据）";
        }
        if (GodotPackLocation.ReadVersion(executablePath) is { } version)
            return $"Godot {version.Version}（{(version.Embedded ? "EXE 内嵌 PCK" : "同名 PCK")} · 运行时待核对）";
        if (ReadLegacyGodotEvidence(executablePath) is { } legacy)
            return $"Godot {legacy.Version}（{legacy.Source} · 运行时待核对）";
        if (Path.GetFileName(executablePath).IndexOf("-Win64-Shipping", StringComparison.OrdinalIgnoreCase)>=0
            && Directory.Exists(Path.Combine(dir, "..", "..", "Content", "Paks")))
            return DescribeUnrealPackage(executablePath, "目录与文件名证据");
        if (UnrealDevelopmentPackageEvidence(executablePath) is { } packageEvidence)
            return DescribeUnrealPackage(executablePath, packageEvidence);
        if (names.Contains("coreclr.dll") || names.Contains("clr.dll")) return ".NET 运行时（引擎未知）";
        if (EmbeddedLua546Evidence.MatchesExecutable(executablePath))
            return $"{EmbeddedLua546Evidence.EnginePrefix}（EXE 版本标记 · 运行时待核对）";
        if (GameMakerDataWinInspector.TryInspect(executablePath, extractSymbols: false) is { } gm)
            return $"GameMaker ({gm.RuntimeKind} · Bytecode {gm.BytecodeVersion} · data.win · 数值为 Float64)";
        if (ChromiumV8Inspector.TryInspect(executablePath, names.Select(g => g.Key)) is { IsNonGameDesktopApp: false } v8)
            return $"Chromium / V8（{v8.ShellKind} · 指针压缩）";
        if (HasNativePeStaticMetadata(executablePath))
            return "原生 PE（MSVC RTTI / 导出符号 · 运行时待核对）";
        return "引擎未知 · 可尝试通用变化观察";
    }

    public static bool IsGameMaker(string? evidence) =>
        !string.IsNullOrEmpty(evidence) && evidence.StartsWith("GameMaker", StringComparison.Ordinal);

    public static bool IsChromiumV8(string? evidence) =>
        !string.IsNullOrEmpty(evidence) && evidence.StartsWith("Chromium / V8（", StringComparison.Ordinal);

    public static bool SupportsDotNetClrReflection(string? evidence) =>
        !string.IsNullOrEmpty(evidence) && evidence.StartsWith(".NET 运行时", StringComparison.Ordinal);

    public static bool SupportsNativePeReflection(string evidence) =>
        !string.IsNullOrEmpty(evidence) && evidence.StartsWith("原生 PE（", StringComparison.Ordinal);

    static readonly string[] NativeMiddlewareDllPrefixes =
    [
        "amd_ags", "d3d", "dxgi", "dxcompiler", "dxil", "gfsdk", "gfesdk", "libxess", "libfbxsdk",
        "nvtoolsext", "nvapi", "physx", "fmod", "wwise", "bink", "steam_api", "gamenetworkingsockets",
        "libsodium", "libprotobuf", "libhttpclient", "libcurl", "tbb", "concrt", "vcomp", "openal",
        "sdl", "glfw", "zlib", "crashpad", "sentry", "vcruntime", "msvcp", "ucrtbase"
    ];

    static bool HasNativePeStaticMetadata(string executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath)) return false;
        if (HasSinglePeStaticMetadata(executablePath)) return true;

        try
        {
            string? dir = Path.GetDirectoryName(executablePath);
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
            var siblingDlls = new DirectoryInfo(dir)
                .EnumerateFiles("*.dll", SearchOption.TopDirectoryOnly)
                .Where(f => f.Length is >= 16384 and <= 128L * 1024 * 1024
                            && !NativeMiddlewareDllPrefixes.Any(p => f.Name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
                .OrderByDescending(f => f.Length)
                .Take(2);
            foreach (var dll in siblingDlls)
            {
                if (HasSinglePeStaticMetadata(dll.FullName)) return true;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
        }
        return false;
    }

    static bool HasSinglePeStaticMetadata(string pePath)
    {
        try
        {
            var info = new FileInfo(pePath);
            if (info.Length is < 256 or > 128L * 1024 * 1024) return false;
            using var stream = File.OpenRead(pePath);
            using var pe = new System.Reflection.PortableExecutable.PEReader(stream, System.Reflection.PortableExecutable.PEStreamOptions.LeaveOpen);
            var headers = pe.PEHeaders;
            if (headers.PEHeader is not { } opt) return false;

            var writable = headers.SectionHeaders
                .Where(s => (s.SectionCharacteristics & System.Reflection.PortableExecutable.SectionCharacteristics.MemWrite) != 0
                            && (s.SectionCharacteristics & System.Reflection.PortableExecutable.SectionCharacteristics.MemExecute) == 0
                            && (s.SectionCharacteristics & System.Reflection.PortableExecutable.SectionCharacteristics.MemRead) != 0)
                .Select(s => ((uint)s.VirtualAddress, (uint)Math.Max(s.VirtualSize, s.SizeOfRawData)))
                .ToArray();

            var exp = opt.ExportTableDirectory;
            if (exp.Size >= 40 && exp.RelativeVirtualAddress > 0 && writable.Length > 0)
            {
                var expData = pe.GetSectionData(exp.RelativeVirtualAddress).GetContent();
                if (expData.Length >= 40)
                {
                    uint numFuncs = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(expData.AsSpan(20, 4));
                    uint addrFuncsRva = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(expData.AsSpan(28, 4));
                    if (numFuncs is > 0 and <= 65536 && addrFuncsRva > 0)
                    {
                        var funcs = pe.GetSectionData((int)addrFuncsRva).GetContent();
                        int check = (int)Math.Min(numFuncs, Math.Min(2048U, (uint)(funcs.Length / 4)));
                        for (int i = 0; i < check; i++)
                        {
                            uint rva = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(funcs.AsSpan(i * 4, 4));
                            if (writable.Any(w => rva >= w.Item1 && rva + 4 <= w.Item1 + w.Item2))
                                return true;
                        }
                    }
                }
            }

            foreach (var sec in headers.SectionHeaders)
            {
                if (sec.SizeOfRawData is <= 0 or > 24 * 1024 * 1024) continue;
                if ((sec.SectionCharacteristics & System.Reflection.PortableExecutable.SectionCharacteristics.MemExecute) != 0) continue;
                var data = pe.GetSectionData(sec.VirtualAddress).GetContent();
                var span = data.AsSpan();
                for (int i = 0; i < span.Length - 6; i++)
                {
                    if (span[i] == (byte)'.' && span[i + 1] == (byte)'?' && span[i + 2] == (byte)'A'
                        && (span[i + 3] == (byte)'V' || span[i + 3] == (byte)'U'))
                    {
                        int end = span.Slice(i, Math.Min(128, span.Length - i)).IndexOf((byte)0);
                        if (end <= 6) continue;
                        string raw = System.Text.Encoding.ASCII.GetString(span.Slice(i + 4, end - 4));
                        if (!raw.EndsWith("@@", StringComparison.Ordinal)) continue;
                        string low = raw.ToLowerInvariant();
                        if (low.Contains("player") || low.Contains("character") || low.Contains("hero")
                            || low.Contains("unit") || low.Contains("inventory") || low.Contains("wallet")
                            || low.Contains("gamestate") || low.Contains("actor"))
                            return true;
                    }
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    public static bool SupportsUnreal427Reflection(string evidence) =>
        evidence.StartsWith("推测 Unreal 4.27.", StringComparison.Ordinal);

    public static bool SupportsUnrealReflection(string evidence) =>
        !string.IsNullOrEmpty(evidence)
        && (evidence.StartsWith("推测 Unreal 4.25.", StringComparison.Ordinal)
            || evidence.StartsWith("推测 Unreal 4.26.", StringComparison.Ordinal)
            || evidence.StartsWith("推测 Unreal 4.27.", StringComparison.Ordinal)
            || evidence.StartsWith("推测 Unreal 5.", StringComparison.Ordinal)
            || evidence.StartsWith("推测 Unreal（", StringComparison.Ordinal));

    static bool HasUnrealDevelopmentPackage(string executablePath) =>
        UnrealDevelopmentPackageEvidence(executablePath) != null;

    static string? UnrealDevelopmentPackageEvidence(string executablePath)
    {
        if (!File.Exists(executablePath)) return null;
        var project = UnrealWin64Project(executablePath);
        if (project == null) return null;
        string executable = Path.GetFileNameWithoutExtension(executablePath);
        if (!string.Equals(executable, project.Name, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(executable, project.Name + "-Win64-Development", StringComparison.OrdinalIgnoreCase))
            return null;
        string paks = Path.Combine(project.FullName, "Content", "Paks");
        if (File.Exists(Path.Combine(paks, project.Name + "-WindowsNoEditor.pak")))
            return "WindowsNoEditor 打包结构";
        if (File.Exists(Path.Combine(paks, project.Name + "-Windows.pak")))
            return "Windows 打包结构";
        if (File.Exists(Path.Combine(paks, "global.utoc")))
            return "IoStore 打包结构";
        return null;
    }

    static DirectoryInfo? UnrealWin64Project(string executablePath)
    {
        var platform = Directory.GetParent(executablePath);
        var binaries = platform?.Parent;
        var project = binaries?.Parent;
        if (project == null || !string.Equals(platform!.Name, "Win64", StringComparison.OrdinalIgnoreCase)
            || !string.Equals(binaries!.Name, "Binaries", StringComparison.OrdinalIgnoreCase)) return null;
        return project;
    }

    internal static string? UnrealPackagedProjectDirectory(string executablePath)
    {
        var project = UnrealWin64Project(executablePath);
        if (project == null) return null;
        bool shipping = Path.GetFileName(executablePath).EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase)
            && Directory.Exists(Path.Combine(project.FullName, "Content", "Paks"));
        return shipping || HasUnrealDevelopmentPackage(executablePath) ? project.FullName : null;
    }

    static string DescribeUnrealPackage(string executablePath, string packageEvidence)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(executablePath);
            // The default Unreal Windows resource sets both numeric versions from the engine build.
            var file = (Major: info.FileMajorPart, Minor: info.FileMinorPart,
                Patch: info.FileBuildPart, Revision: info.FilePrivatePart);
            var product = (info.ProductMajorPart, info.ProductMinorPart, info.ProductBuildPart, info.ProductPrivatePart);
            if (file == product && (file.Major is 4 or 5) && file.Revision == 0)
                return $"推测 Unreal {file.Major}.{file.Minor}.{file.Patch}（{packageEvidence} · EXE 固定版本）";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            // Packaging evidence is still available without a version resource.
        }
        return $"推测 Unreal（{packageEvidence}）";
    }

    static string? ReadUnityProductVersion(string module)
    {
        try
        {
            var info = FileVersionInfo.GetVersionInfo(module);
            if (info.CompanyName != "Unity Technologies" || info.ProductName != "Unity"
                || (info.InternalName is { Length: > 0 } && info.InternalName != "UnityPlayer")
                || info.ProductVersion is not { Length: > 0 and <= 112 } product)
                return null;
            var version = UnityProductVersion.Match(product);
            return version.Success ? version.Groups["version"].Value : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or Win32Exception)
        {
            return null;
        }
    }

    static (string Version, string Source)? ReadLegacyGodotEvidence(string executable)
    {
        try
        {
            using var image = File.OpenRead(executable);
            using var reader = new PEReader(image, PEStreamOptions.LeaveOpen);
            var headers = reader.PEHeaders;
            if (headers.PEHeader is not { } header || headers.IsDll || headers.CorHeader != null
                || (headers.CoffHeader.Machine, header.Magic) is not ((Machine.I386, PEMagic.PE32) or (Machine.Amd64, PEMagic.PE32Plus))
                || headers.SectionHeaders.Length is < 1 or > 96)
                return null;

            // An overlay or shared data.pck never supplies executable identity.
            var dataSections = headers.SectionHeaders.Where(section => section.Name == ".rdata").ToArray();
            if (dataSections.Length == 0 && ReadPackedGodotVersion(image, headers, header) is { } resourceVersion)
                return (resourceVersion, "EXE 版本资源");
            if (dataSections is not [var section]) return null;
            const SectionCharacteristics required = SectionCharacteristics.ContainsInitializedData | SectionCharacteristics.MemRead;
            const SectionCharacteristics forbidden = SectionCharacteristics.ContainsCode | SectionCharacteristics.MemExecute | SectionCharacteristics.MemWrite;
            int count = Math.Min(section.SizeOfRawData, section.VirtualSize);
            long start = section.PointerToRawData, end = start + section.SizeOfRawData;
            if ((section.SectionCharacteristics & (required | forbidden)) != required || count is <= 0 or > LegacyDataBudget
                || header.SizeOfHeaders <= 0 || start < header.SizeOfHeaders || end > image.Length
                || section.VirtualAddress < header.SizeOfHeaders || (long)section.VirtualAddress + section.VirtualSize > header.SizeOfImage
                || headers.SectionHeaders.Any(other => other.Name != ".rdata" && other.SizeOfRawData > 0
                    && other.PointerToRawData < end && (long)other.PointerToRawData + other.SizeOfRawData > start))
                return null;

            var bytes = new byte[count];
            image.Position = start;
            image.ReadExactly(bytes);
            ReadOnlySpan<byte> marker = "Godot Engine v"u8;
            string? version = null;
            int position = 0;
            while (true)
            {
                int offset = bytes.AsSpan(position).IndexOf(marker);
                if (offset < 0) break;
                int beginning = position + offset;
                position = beginning + marker.Length;
                if (beginning > 0 && bytes[beginning - 1] != 0) continue;
                var literal = bytes.AsSpan(beginning, Math.Min(MaximumBannerLength, bytes.Length - beginning));
                int terminator = literal.IndexOf((byte)0);
                if (terminator < 0) continue;
                var banner = LegacyGodotHelp.Match(Encoding.ASCII.GetString(literal[..terminator]));
                if (!banner.Success) continue;
                string candidate = banner.Groups["version"].Value;
                if (version != null && version != candidate) return null;
                version = candidate;
            }
            return version is null ? null : (version, "EXE 帮助横幅");
        }
        catch (Exception error) when (error is BadImageFormatException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static string? ReadPackedGodotVersion(Stream image, PEHeaders headers, PEHeader header)
    {
        // The official packed 2.0 executable has no readable help banner. Its
        // version resource is outside the packed data and can be read directly.
        if (headers.SectionHeaders is not [var zero, var packed, var section]
            || (headers.CoffHeader.Characteristics & Characteristics.ExecutableImage) == 0
            || zero.Name != "UPX0" || zero.SizeOfRawData != 0 || zero.VirtualSize <= 0
            || (zero.SectionCharacteristics & (SectionCharacteristics.MemExecute | SectionCharacteristics.MemWrite))
                != (SectionCharacteristics.MemExecute | SectionCharacteristics.MemWrite)
            || packed.Name != "UPX1" || packed.SizeOfRawData <= 0 || packed.PointerToRawData <= 0
            || packed.VirtualSize < packed.SizeOfRawData
            || (packed.SectionCharacteristics & SectionCharacteristics.MemExecute) == 0
            || section.Name != ".rsrc"
            || (section.SectionCharacteristics & (SectionCharacteristics.ContainsInitializedData
                | SectionCharacteristics.MemRead | SectionCharacteristics.MemExecute))
                != (SectionCharacteristics.ContainsInitializedData | SectionCharacteristics.MemRead))
            return null;

        DirectoryEntry directory = header.ResourceTableDirectory;
        long relative = (long)directory.RelativeVirtualAddress - section.VirtualAddress;
        long rawEnd = (long)section.PointerToRawData + section.SizeOfRawData;
        if (directory.Size is < 16 or > LegacyResourceBudget || relative < 0
            || relative + directory.Size > Math.Min(section.VirtualSize, section.SizeOfRawData)
            || header.SizeOfHeaders <= 0 || section.PointerToRawData < header.SizeOfHeaders || rawEnd > image.Length
            || zero.VirtualAddress < header.SizeOfHeaders
            || (long)zero.VirtualAddress + zero.VirtualSize > packed.VirtualAddress
            || (long)packed.VirtualAddress + packed.VirtualSize > section.VirtualAddress
            || (long)section.VirtualAddress + section.VirtualSize > header.SizeOfImage
            || (long)packed.PointerToRawData + packed.SizeOfRawData > section.PointerToRawData)
            return null;

        var bytes = new byte[directory.Size];
        image.Position = section.PointerToRawData + relative;
        image.ReadExactly(bytes);
        ReadOnlySpan<byte> resources = bytes;
        const uint versionType = 16;
        if (ResourceEntry(resources, ResourceDirectoryFlag, versionType) is not { } type
            || ResourceEntry(resources, type, 1, single: true) is not { } name
            || ResourceEntry(resources, name, null, single: true) is not { } leaf
            || (leaf & ResourceDirectoryFlag) != 0 || (leaf & 3) != 0 || leaf > resources.Length - 16)
            return null;

        ReadOnlySpan<byte> entry = resources[(int)leaf..];
        long valueOffset = (long)BinaryPrimitives.ReadUInt32LittleEndian(entry) - directory.RelativeVirtualAddress;
        uint size = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        if (valueOffset < 0 || (valueOffset & 3) != 0 || size is < 52 or > 8192 || valueOffset + size > resources.Length)
            return null;
        return ReadGodotResourceVersion(resources.Slice((int)valueOffset, (int)size));
    }

    static uint? ResourceEntry(ReadOnlySpan<byte> data, uint directory, uint? id, bool single = false)
    {
        int offset = (int)(directory & ~ResourceDirectoryFlag);
        if ((directory & ResourceDirectoryFlag) == 0 || (offset & 3) != 0 || offset > data.Length - 16)
            return null;
        int count = BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 12)..])
            + BinaryPrimitives.ReadUInt16LittleEndian(data[(offset + 14)..]);
        if ((single && count != 1) || count > (data.Length - offset - 16) / 8)
            return null;

        uint? result = null;
        for (int index = 0; index < count; index++)
        {
            ReadOnlySpan<byte> entry = data[(offset + 16 + index * 8)..];
            uint key = BinaryPrimitives.ReadUInt32LittleEndian(entry);
            if (key > ushort.MaxValue || (id.HasValue && key != id.Value)) continue;
            if (result.HasValue) return null;
            result = BinaryPrimitives.ReadUInt32LittleEndian(entry[4..]);
        }
        return result;
    }

    static string? ReadGodotResourceVersion(ReadOnlySpan<byte> data)
    {
        if (!ReadVersionBlock(data, out var root) || root.Key != "VS_VERSION_INFO"
            || root.Length != data.Length || root.Text || root.ValueBytes != 52)
            return null;
        ReadOnlySpan<byte> value = data[root.ValueOffset..];
        uint majorMinor = BinaryPrimitives.ReadUInt32LittleEndian(value[8..]);
        uint patchBuild = BinaryPrimitives.ReadUInt32LittleEndian(value[12..]);
        uint minor = majorMinor & 0xffff, patch = patchBuild >> 16;
        if (BinaryPrimitives.ReadUInt32LittleEndian(value) != 0xfeef04bd
            || BinaryPrimitives.ReadUInt32LittleEndian(value[4..]) != 0x00010000
            || majorMinor >> 16 != 2 || minor > 1 || patch > 999 || (patchBuild & 0xffff) != 0
            || BinaryPrimitives.ReadUInt32LittleEndian(value[16..]) != majorMinor
            || BinaryPrimitives.ReadUInt32LittleEndian(value[20..]) != patchBuild
            || BinaryPrimitives.ReadUInt32LittleEndian(value[36..]) != 1)
            return null;

        ReadOnlySpan<byte> strings = VersionChild(data[root.ChildrenOffset..], "StringFileInfo");
        if (!ReadVersionBlock(strings, out var stringInfo) || !stringInfo.Text || stringInfo.ValueBytes != 0)
            return null;
        ReadOnlySpan<byte> table = strings[stringInfo.ChildrenOffset..];
        if (!ReadVersionBlock(table, out var language) || !language.Text || language.ValueBytes != 0
            || language.Length != table.Length)
            return null;

        ReadOnlySpan<byte> fields = table[language.ChildrenOffset..];
        if (ReadVersionText(fields, "CompanyName") != "Godot Engine"
            || ReadVersionText(fields, "ProductName") != "Godot Engine"
            || ReadVersionText(fields, "LegalCopyright") is not { } copyright || !LegacyGodotCopyright.IsMatch(copyright)
            || ReadVersionText(fields, "FileVersion") is not { } fileVersion
            || ReadVersionText(fields, "ProductVersion") is not { } productVersion)
            return null;

        string version = FormattableString.Invariant($"2.{minor}");
        switch (ReadVersionText(fields, "FileDescription"))
        {
            // Godot 2.0's resource schema omits patch in both fixed numbers and texts.
            case "Godot Engine Editor (alpha)" or "Godot Engine Editor (stable)":
                return minor == 0 && patch == 0 && fileVersion == productVersion && HasResourceRevision(fileVersion, version)
                    ? version : null;
            // Godot 2.1 puts patch in FileVersion and can omit zero in ProductVersion.
            case "Godot Engine Editor":
                string full = FormattableString.Invariant($"{version}.{patch}");
                if (minor != 1 || fileVersion != full
                    || !(HasResourceRevision(productVersion, full) || (patch == 0 && HasResourceRevision(productVersion, version))))
                    return null;
                return patch == 0 ? version : full;
            default:
                return null;
        }
    }

    static bool HasResourceRevision(string text, string version)
    {
        return text.Length > version.Length + 1 && text[version.Length] == '.'
            && text.StartsWith(version, StringComparison.Ordinal)
            && LegacyGodotResourceRevision.IsMatch(text[(version.Length + 1)..]);
    }

    static string? ReadVersionText(ReadOnlySpan<byte> fields, string key)
    {
        var field = VersionChild(fields, key);
        if (!ReadVersionBlock(field, out var block) || !block.Text || block.ValueBytes < sizeof(char)) return null;
        string text = Encoding.Unicode.GetString(field.Slice(block.ValueOffset, block.ValueBytes));
        return text[^1] == '\0' && text.IndexOf('\0') == text.Length - 1 ? text[..^1] : null;
    }

    static ReadOnlySpan<byte> VersionChild(ReadOnlySpan<byte> data, string key)
    {
        ReadOnlySpan<byte> match = default;
        while (!data.IsEmpty)
        {
            if (!ReadVersionBlock(data, out var child)) return default;
            if (child.Key == key)
            {
                if (!match.IsEmpty) return default;
                match = data[..child.Length];
            }
            data = data[Math.Min(AlignVersionBlock(child.Length), data.Length)..];
        }
        return match;
    }

    readonly record struct VersionBlock(string Key, int Length, int ValueOffset, int ValueBytes, int ChildrenOffset, bool Text);

    static bool ReadVersionBlock(ReadOnlySpan<byte> block, out VersionBlock value)
    {
        value = default;
        if (block.Length < 8) return false;
        int length = BinaryPrimitives.ReadUInt16LittleEndian(block);
        int valueLength = BinaryPrimitives.ReadUInt16LittleEndian(block[2..]);
        int type = BinaryPrimitives.ReadUInt16LittleEndian(block[4..]);
        if (length < 8 || length > block.Length || type > 1) return false;
        int end = 6;
        while (end + 1 < length && BinaryPrimitives.ReadUInt16LittleEndian(block[end..]) != 0) end += 2;
        if (end + 1 >= length) return false;
        int offset = AlignVersionBlock(end + 2);
        int bytes = type == 1 ? valueLength * 2 : valueLength;
        if (offset + bytes > length) return false;
        value = new(Encoding.Unicode.GetString(block[6..end]), length, offset, bytes,
            Math.Min(AlignVersionBlock(offset + bytes), length), type == 1);
        return true;
    }

    static int AlignVersionBlock(int offset) => (offset + 3) & ~3;
}
