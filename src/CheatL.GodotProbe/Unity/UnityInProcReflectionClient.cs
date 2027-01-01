// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Globalization;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using CheatL.Core;
using static CheatL.GodotProbe.Unity.UnityMonoRuntimeDiscovery;

namespace CheatL.GodotProbe.Unity;

internal enum UnityInProcRuntimeKind : uint
{
    None = 0,
    Mono = 1,
    Il2Cpp = 2
}

internal sealed record UnityInProcFieldSpec(
    UnityInProcRuntimeKind RuntimeKind,
    ulong FieldAddress,
    ulong OwnerAddress,
    ulong GuardAddress,
    ulong GuardExpected,
    ulong StaticSlotAddress,
    uint FieldOffset,
    byte ValueType,
    byte EntryKind,
    string ImageName,
    string ClassName,
    string FieldName,
    string SingletonName,
    string LogicalName,
    string TargetType,
    double Minimum,
    double Maximum,
    bool IntegerOnly,
    int EvidenceRank);

internal sealed record UnityInProcDiscoveryResult(
    UnityInProcRuntimeKind RuntimeKind,
    string RuntimeModule,
    int AssemblyCount,
    int ClassCount,
    IReadOnlyList<UnityInProcFieldSpec> Specs,
    IReadOnlyList<Godot4TrialTarget> Targets,
    string Summary);

/// <summary>
/// The legacy native asset must never run for Mono, including mixed or ambiguous runtime evidence.
/// </summary>
internal static unsafe class UnityInProcReflectionClient
{
    const uint UpMagic = 0x50554C43u; // 'CLUP'
    const uint UpVersion = 1u;
    const int MaxEntries = 512;

    const uint StatusCompleted = 1u << 0;
    const uint StatusSuccess = 1u << 1;

    sealed record TimedOutProbeState(IntPtr ProcessHandle, IntPtr ThreadHandle, IntPtr RemoteAlloc, long RecordedTickMs);

    const int MaxTimedOutProbes = 64;
    static readonly ConcurrentDictionary<(int Pid, long StartTicks), TimedOutProbeState> TimedOutInFlightProbes = new();

    static void PruneTimedOutProbes()
    {
        foreach (var kv in TimedOutInFlightProbes)
        {
            var state = kv.Value;
            bool processExited = !GetProcessTimes(state.ProcessHandle, out long cft, out _, out _, out _)
                || (kv.Key.StartTicks > 0 && (cft < 0 || DateTime.FromFileTimeUtc(cft).Ticks != kv.Key.StartTicks));
            bool threadFinished = !processExited && state.ThreadHandle != IntPtr.Zero && WaitForSingleObject(state.ThreadHandle, 0u) == 0u;
            if (!processExited && !threadFinished)
                continue;
            if (!TimedOutInFlightProbes.TryRemove(kv.Key, out var removed))
                continue;
            if (threadFinished && removed.RemoteAlloc != IntPtr.Zero)
                VirtualFreeEx(removed.ProcessHandle, removed.RemoteAlloc, 0, MemRelease);
            if (removed.ThreadHandle != IntPtr.Zero) CloseHandle(removed.ThreadHandle);
            if (removed.ProcessHandle != IntPtr.Zero) CloseHandle(removed.ProcessHandle);
        }
    }

    const byte KindStaticScalar = 1;
    const byte KindSingletonScalar = 2;
    const byte KindNestedScalar = 3;

    const uint ProcessCreateThread = 0x0002;
    const uint ProcessVmOperation = 0x0008;
    const uint ProcessVmRead = 0x0010;
    const uint ProcessVmWrite = 0x0020;
    const uint ProcessQueryInformation = 0x0400;
    const uint MemCommit = 0x1000;
    const uint MemReserve = 0x2000;
    const uint MemRelease = 0x8000;
    const uint PageReadWrite = 0x04;

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct NativeEntry
    {
        public ulong FieldAddress;
        public ulong OwnerAddress;
        public ulong GuardAddress;
        public ulong GuardExpected;
        public ulong StaticSlotAddress;
        public uint FieldOffset;
        public byte ValueType;
        public byte EntryKind;
        public ushort FieldFlags;
        public fixed byte ImageName[36];
        public fixed byte ClassName[56];
        public fixed byte FieldName[56];
        public fixed byte SingletonName[40];
        public fixed byte Reserved[20];
    }

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    struct NativeHeader
    {
        public uint Magic;
        public uint Version;
        public uint RuntimeKind;
        public uint StatusFlags;
        public uint AssemblyCount;
        public uint ClassCount;
        public uint EntryCount;
        public uint DiagCode;
        public ulong ModuleBase;
        public fixed byte RuntimeModule[24];
    }

    internal static int HeaderSize => sizeof(NativeHeader);
    internal static int EntryStride => sizeof(NativeEntry);
    internal static int SharedSize => sizeof(NativeHeader) + MaxEntries * sizeof(NativeEntry);

    static readonly string[] PriorityKeywords =
    [
        "hp", "health", "life", "maxhp", "maxhealth", "heart",
        "gold", "coin", "money", "cash", "gem", "currency", "crystal", "credit", "resource",
        "mana", "mp", "stamina", "energy", "shield", "armor", "defense", "defence",
        "damage", "attack", "atk", "power", "crit", "speed", "ammo", "bullet", "clip",
        "score", "exp", "xp", "level", "wave", "key", "turn", "action", "move", "step"
    ];

    internal static bool BlockFallback(IReadOnlyList<ModuleInfo> modules, bool watchOnly, bool hasExternalResult) =>
        watchOnly || hasExternalResult || modules.Any(m =>
            m.Name.Equals("mono.dll", StringComparison.OrdinalIgnoreCase)
            || m.Name.StartsWith("mono-", StringComparison.OrdinalIgnoreCase)
            || m.Name.StartsWith("libmono", StringComparison.OrdinalIgnoreCase))
        || modules.Count(m => m.Name.Equals("GameAssembly.dll", StringComparison.OrdinalIgnoreCase)) != 1;

    internal static UnityInProcDiscoveryResult? TryDiscover(
        IMemorySource source,
        BoundedReader reader,
        string identity,
        bool canEdit,
        int timeoutMs = 3500)
    {
        if (!canEdit || BlockFallback(source.Modules, watchOnly: !canEdit, hasExternalResult: false)
            || source is not NativeMemorySource || !source.IsAlive)
            return null;
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
            return null;
        if (AntiCheatPreflight.Inspect(source.ExecutablePath, source.Modules).Level != AntiCheatEvidenceLevel.NotObserved)
            return null;
        var procKey = (source.ProcessId, source.StartTicks);
        PruneTimedOutProbes();
        if (TimedOutInFlightProbes.ContainsKey(procKey))
            return null;

        IntPtr hProc = OpenProcess(
            ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation | ProcessVmRead | ProcessVmWrite,
            false, source.ProcessId);
        if (hProc == IntPtr.Zero)
            return null;

        IntPtr remoteAlloc = IntPtr.Zero;
        IntPtr remoteThread = IntPtr.Zero;
        bool safeToFreeRemoteAlloc = true;
        bool ownershipTransferred = false;
        MemoryMappedFile? mmf = null;
        MemoryMappedViewAccessor? view = null;
        EventWaitHandle? doneEvent = null;
        byte* viewPtr = null;
        bool acquired = false;
        try
        {
            if (source.StartTicks > 0 && (!GetProcessTimes(hProc, out long creationFileTime, out _, out _, out _)
                || creationFileTime < 0
                || DateTime.FromFileTimeUtc(creationFileTime).Ticks != source.StartTicks))
                return null;
            if (!IsWow64Process(hProc, out bool wow64) || wow64)
                return null;

            string mapName = $"Local\\CheatL_UnityProbe_{source.ProcessId}";
            string evtName = $"Local\\CheatL_UnityProbe_Done_{source.ProcessId}";
            mmf = MemoryMappedFile.CreateOrOpen(mapName, SharedSize, MemoryMappedFileAccess.ReadWrite);
            view = mmf.CreateViewAccessor(0, SharedSize, MemoryMappedFileAccess.ReadWrite);
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref viewPtr);
            acquired = true;
            new Span<byte>(viewPtr, SharedSize).Clear();

            var hdr = (NativeHeader*)viewPtr;
            hdr->Magic = UpMagic;
            hdr->Version = UpVersion;

            doneEvent = new EventWaitHandle(false, EventResetMode.ManualReset, evtName);
            doneEvent.Reset();

            string dllPath = MaterializeProbeDll();
            byte[] pathBytes = Encoding.Unicode.GetBytes(dllPath + "\0");
            remoteAlloc = VirtualAllocEx(hProc, IntPtr.Zero, (nuint)pathBytes.Length, MemCommit | MemReserve, PageReadWrite);
            if (remoteAlloc == IntPtr.Zero)
                return null;
            if (!WriteProcessMemory(hProc, remoteAlloc, pathBytes, (nuint)pathBytes.Length, out nuint written)
                || written != (nuint)pathBytes.Length)
                return null;

            IntPtr k32 = GetModuleHandleW("kernel32.dll");
            IntPtr loadLibW = k32 == IntPtr.Zero ? IntPtr.Zero : GetProcAddress(k32, "LoadLibraryW");
            if (loadLibW == IntPtr.Zero)
                return null;

            safeToFreeRemoteAlloc = false;
            remoteThread = CreateRemoteThread(hProc, IntPtr.Zero, 0, loadLibW, remoteAlloc, 0, out _);
            if (remoteThread == IntPtr.Zero)
            {
                safeToFreeRemoteAlloc = true;
                return null;
            }

            // Enforce one shared timeout budget across LoadLibraryW wait and doneEvent wait so total wait
            // never exceeds timeoutMs, and only free remoteAlloc once LoadLibraryW thread has strictly exited.
            int totalBudgetMs = Math.Clamp(timeoutMs, 500, 5000);
            var deadline = System.Diagnostics.Stopwatch.StartNew();
            uint waitResult = WaitForSingleObject(remoteThread, (uint)totalBudgetMs);
            if (waitResult == 0u)
                safeToFreeRemoteAlloc = true;

            int remainingForEvent = Math.Max(0, totalBudgetMs - (int)deadline.ElapsedMilliseconds);
            bool probeCompleted = doneEvent.WaitOne(remainingForEvent);
            if (!safeToFreeRemoteAlloc && WaitForSingleObject(remoteThread, 0u) == 0u)
                safeToFreeRemoteAlloc = true;

            if (!safeToFreeRemoteAlloc || !probeCompleted)
            {
                if (TimedOutInFlightProbes.Count < MaxTimedOutProbes
                    && TimedOutInFlightProbes.TryAdd(procKey, new TimedOutProbeState(hProc, remoteThread, remoteAlloc, Environment.TickCount64)))
                {
                    ownershipTransferred = true;
                }
                return null;
            }

            if (Volatile.Read(ref hdr->Magic) != UpMagic || Volatile.Read(ref hdr->Version) != UpVersion)
                return null;
            uint flags = Volatile.Read(ref hdr->StatusFlags);
            if ((flags & StatusCompleted) == 0 || (flags & StatusSuccess) == 0)
                return null;
            if (hdr->EntryCount > (uint)MaxEntries)
                return null;
            if (hdr->ModuleBase == 0 || !source.Modules.Any(m => m.Address == hdr->ModuleBase))
                return null;

            var rtKind = (UnityInProcRuntimeKind)hdr->RuntimeKind;
            if (rtKind != UnityInProcRuntimeKind.Il2Cpp)
                return null;

            string rtMod = ReadAscii(hdr->RuntimeModule, 24);
            int asmCount = (int)hdr->AssemblyCount;
            int clsCount = (int)hdr->ClassCount;
            int rawCount = (int)Math.Min(hdr->EntryCount, (uint)MaxEntries);
            var rawEntries = (NativeEntry*)(viewPtr + sizeof(NativeHeader));

            var specs = new List<UnityInProcFieldSpec>(rawCount);
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            var seenAddrTypes = new HashSet<(ulong, byte)>();
            string prefix = rtKind == UnityInProcRuntimeKind.Mono ? "mono" : "il2cpp";

            for (int i = 0; i < rawCount; i++)
            {
                ref NativeEntry e = ref rawEntries[i];
                if (e.EntryKind is not (KindStaticScalar or KindSingletonScalar or KindNestedScalar))
                    continue;
                if (!IsValidFieldAddress(e.FieldAddress)) continue;
                if (e.EntryKind == KindStaticScalar && !IsValidStaticScalarEntry(e.FieldAddress, e.OwnerAddress, e.StaticSlotAddress, e.FieldOffset, e.GuardAddress, e.GuardExpected))
                    continue;
                if (!TryMapScalarMeta(e.ValueType, out string targetType, out double min, out double max, out bool intOnly))
                    continue;
                if (!seenAddrTypes.Add((e.FieldAddress, e.ValueType)))
                    continue;

                string img = ReadAscii(rawEntries[i].ImageName, 36);
                string cls = ReadAscii(rawEntries[i].ClassName, 56);
                string fld = ReadAscii(rawEntries[i].FieldName, 56);
                string sng = ReadAscii(rawEntries[i].SingletonName, 40);
                if (cls.Length == 0 || fld.Length == 0) continue;
                if (IsVisualOrAudioNoiseField(fld) || InferUnityClassTopology(cls) == "tool") continue;

                string logical = sng.Length > 0
                    ? $"{prefix}.{cls}.{sng}.{fld}"
                    : $"{prefix}.{cls}.{fld}";
                if (!seenNames.Add(logical))
                {
                    logical = $"{logical}_{e.FieldOffset:X}";
                    if (!seenNames.Add(logical)) continue;
                }

                int rank = ComputeEvidenceRank(cls, fld, e.EntryKind, targetType);
                specs.Add(new UnityInProcFieldSpec(
                    rtKind, e.FieldAddress, e.OwnerAddress, e.GuardAddress, e.GuardExpected,
                    e.StaticSlotAddress, e.FieldOffset, e.ValueType, e.EntryKind,
                    img, cls, fld, sng, logical, targetType, min, max, intOnly, rank));
            }

            // Rank gameplay-relevant fields first with per-class fair quota so no single manager crowds out others
            specs.Sort(static (a, b) =>
            {
                int r = b.EvidenceRank.CompareTo(a.EvidenceRank);
                return r != 0 ? r : string.Compare(a.LogicalName, b.LogicalName, StringComparison.Ordinal);
            });
            var selectedSpecs = SelectWithPerClassQuota(specs, static s => s.ClassName, maxTargets: 256, perClassPass1: 20);

            var targets = new List<Godot4TrialTarget>(selectedSpecs.Count);
            var keptSpecs = new List<UnityInProcFieldSpec>(selectedSpecs.Count);
            foreach (var spec in selectedSpecs)
            {
                if (ReadCurrent(reader, spec, identity, canEdit) is { } target)
                {
                    keptSpecs.Add(spec);
                    targets.Add(target);
                }
            }

            string rtLabel = rtKind == UnityInProcRuntimeKind.Mono ? "Mono" : "IL2CPP";
            string summary = targets.Count > 0
                ? $"已通过进程内 {rtLabel} 运行时反射定位 {targets.Count} 项托管字段（遍历 {asmCount} 程序集 / {clsCount} 类，探针已自卸载；支持安全试改与锁定）。"
                : $"进程内 {rtLabel} 运行时反射已完成（遍历 {asmCount} 程序集 / {clsCount} 类，暂未发现活跃标量）。";
            return new UnityInProcDiscoveryResult(rtKind, rtMod, asmCount, clsCount, keptSpecs, targets, summary);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or Win32Exception or InvalidOperationException or ArgumentOutOfRangeException or TimeoutException)
        {
            return null;
        }
        finally
        {
            if (!ownershipTransferred)
            {
                if (remoteThread != IntPtr.Zero) CloseHandle(remoteThread);
                if (remoteAlloc != IntPtr.Zero && safeToFreeRemoteAlloc) VirtualFreeEx(hProc, remoteAlloc, 0, MemRelease);
                CloseHandle(hProc);
            }
            doneEvent?.Dispose();
            if (acquired && view != null) view.SafeMemoryMappedViewHandle.ReleasePointer();
            view?.Dispose();
            mmf?.Dispose();
        }
    }

    static bool IsValidFieldAddress(ulong address) => address >= 0x10000UL && address < 0x00007FFFFFFFFFFFUL;

    internal static bool IsValidStaticScalarEntry(
        ulong fieldAddress, ulong ownerAddress, ulong staticSlotAddress, uint fieldOffset,
        ulong guardAddress, ulong guardExpected)
    {
        if (!IsValidFieldAddress(fieldAddress)) return false;
        if (guardAddress != 0 || guardExpected != 0)
            return guardAddress != 0 && guardExpected != 0 && IsValidFieldAddress(guardAddress);
        return IsValidFieldAddress(ownerAddress)
            && fieldOffset <= 0x10000u
            && ownerAddress + fieldOffset == fieldAddress
            && staticSlotAddress == fieldAddress;
    }

    internal static Godot4TrialTarget? ReadCurrent(
        BoundedReader reader,
        UnityInProcFieldSpec spec,
        string identity,
        bool canEdit)
    {
        if (spec.RuntimeKind != UnityInProcRuntimeKind.Il2Cpp || !IsValidFieldAddress(spec.FieldAddress)) return null;
        if (spec.EntryKind == KindStaticScalar
            && !IsValidStaticScalarEntry(spec.FieldAddress, spec.OwnerAddress, spec.StaticSlotAddress, spec.FieldOffset, spec.GuardAddress, spec.GuardExpected))
            return null;

        var contextGuards = new List<Godot4MemoryGuard>();
        if (spec.EntryKind != KindStaticScalar && spec.StaticSlotAddress != 0)
        {
            if (!IsValidFieldAddress(spec.StaticSlotAddress)) return null;
            if (reader.Raw(spec.StaticSlotAddress, 8) is not { } slotRaw
                || BinaryPrimitives.ReadUInt64LittleEndian(slotRaw) != spec.OwnerAddress)
                return null;
            byte[] expectedSlot = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(expectedSlot, spec.OwnerAddress);
            contextGuards.Add(new Godot4MemoryGuard(spec.StaticSlotAddress, expectedSlot));
        }

        ulong guardAddr = 0;
        byte[]? guardBytes = null;
        if (spec.GuardAddress != 0 || spec.GuardExpected != 0)
        {
            if (spec.GuardAddress == 0 || spec.GuardExpected == 0 || !IsValidFieldAddress(spec.GuardAddress))
                return null;
            if (reader.Raw(spec.GuardAddress, 8) is not { } headerRaw
                || BinaryPrimitives.ReadUInt64LittleEndian(headerRaw) != spec.GuardExpected)
                return null;
            guardAddr = spec.GuardAddress;
            guardBytes = new byte[8];
            BinaryPrimitives.WriteUInt64LittleEndian(guardBytes, spec.GuardExpected);
        }
        if (spec.EntryKind != KindStaticScalar && contextGuards.Count == 0 && guardAddr == 0)
            return null;

        int width = ScalarByteSize(spec.TargetType);
        if (width <= 0 || reader.Raw(spec.FieldAddress, width) is not { } raw)
            return null;

        if (!TryFormatScalar(spec.ValueType, spec.TargetType, raw, out string textValue))
            return null;

        string rtTag = spec.RuntimeKind == UnityInProcRuntimeKind.Mono ? "Mono" : "IL2CPP";
        string group = spec.EntryKind switch
        {
            KindStaticScalar => $"{rtTag} 进程内反射（静态）",
            KindSingletonScalar => $"{rtTag} 进程内反射（单例）",
            _ => $"{rtTag} 进程内反射（子对象）"
        };
        string ownerDesc = spec.SingletonName.Length > 0
            ? $"{spec.ClassName}.{spec.SingletonName}.{spec.FieldName}"
            : $"{spec.ClassName}.{spec.FieldName}";
        string note = $"进程内 {rtTag} 反射定位 · {spec.ImageName} · {ownerDesc} (+0x{spec.FieldOffset:X})";

        var attr = new EngineAttribute(
            spec.LogicalName,
            textValue,
            spec.TargetType,
            Label: "",
            Note: note,
            CanTrialWrite: canEdit,
            SourceName: spec.FieldName,
            Group: group,
            EvidenceRank: spec.EvidenceRank,
            CanConfirmEffect: canEdit,
            CanLock: canEdit)
        {
            LiveLockTarget = canEdit && spec.TargetType != "Bool",
            ShowInQuickPanel = spec.EvidenceRank >= 8,
            Structure = new AttributeStructure(
                OwnerClassToken: spec.ClassName,
                Topology: spec.EntryKind == KindStaticScalar ? "StaticScalar" : "SingletonInstance",
                StorageKind: $"{rtTag}InProc")
        };

        var storage = new Godot4Storage(
            spec.FieldAddress,
            raw,
            attr,
            GuardAddress: guardAddr,
            GuardBytes: guardBytes,
            ContextGuards: contextGuards.Count > 0 ? contextGuards : null);
        string fingerprint = $"{rtTag.ToLowerInvariant()}-inproc:{spec.ImageName}:{spec.ClassName}:{spec.FieldName}:0x{spec.FieldOffset:X}";
        var target = new Godot4TrialTarget(identity, fingerprint, storage, spec.Minimum, spec.Maximum, spec.IntegerOnly);
        string binding = Godot4Trial.StorageBinding(target);
        return target with { Storage = storage with { Field = attr with { StorageBinding = binding } } };
    }

    internal static string MaterializeProbeDll(string? targetDirectory = null)
    {
        var assembly = typeof(UnityInProcReflectionClient).Assembly;
        using var stream = assembly.GetManifestResourceStream("CheatL.UnityProbe.dll")
            ?? throw new InvalidDataException("缺少内嵌的 CheatL.UnityProbe.dll 资源。");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        byte[] bytes = ms.ToArray();
        byte[] expectedSha = SHA256.HashData(bytes);
        string hash = Convert.ToHexString(expectedSha)[..16];
        string dir = targetDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData) is { Length: > 0 } localApp
                ? localApp : Path.GetTempPath(),
            "CheatL");
        Directory.CreateDirectory(dir);
        string path = Path.Combine(dir, $"CheatL.UnityProbe.{hash}.dll");
        bool validExisting = false;
        if (File.Exists(path))
        {
            try
            {
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length == bytes.Length)
                    validExisting = SHA256.HashData(fs).AsSpan().SequenceEqual(expectedSha);
            }
            catch (IOException) { }
        }
        if (!validExisting)
        {
            string tmp = path + $".{Environment.ProcessId}.{Guid.NewGuid():N}.tmp";
            File.WriteAllBytes(tmp, bytes);
            try { File.Move(tmp, path, overwrite: true); }
            catch (IOException)
            {
                try { File.Delete(tmp); } catch { }
                if (!File.Exists(path)) throw;
                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (fs.Length != bytes.Length || !SHA256.HashData(fs).AsSpan().SequenceEqual(expectedSha))
                    throw new IOException("已有探针 DLL 校验不匹配，拒绝加载。");
            }
        }
        return path;
    }

    internal static bool TryMapScalarMeta(byte valueType, out string targetType, out double min, out double max, out bool intOnly)
    {
        if (MapScalarType(valueType) is { } mapped)
        {
            targetType = mapped.TargetType;
            min = mapped.Min;
            max = mapped.Max;
            intOnly = mapped.IntOnly;
            return true;
        }
        targetType = ""; min = 0; max = 0; intOnly = false;
        return false;
    }

    static int ComputeEvidenceRank(string className, string fieldName, byte entryKind, string targetType)
    {
        if (IsVisualOrAudioNoiseField(fieldName))
            return 1;
        if (InferUnityClassTopology(className) == "tool")
            return 2;

        int score = entryKind == KindSingletonScalar ? 64 : entryKind == KindNestedScalar ? 60 : 54;
        string lowerField = fieldName.ToLowerInvariant();
        string lowerClass = className.ToLowerInvariant();
        foreach (string kw in PriorityKeywords)
        {
            if (lowerField.Contains(kw, StringComparison.Ordinal)) { score += 26; break; }
        }
        if (lowerClass.Contains("player", StringComparison.Ordinal)
            || lowerClass.Contains("hero", StringComparison.Ordinal)
            || lowerClass.Contains("character", StringComparison.Ordinal)
            || lowerClass.Contains("inventory", StringComparison.Ordinal)
            || lowerClass.Contains("resource", StringComparison.Ordinal)
            || lowerClass.Contains("game", StringComparison.Ordinal)
            || lowerClass.Contains("stat", StringComparison.Ordinal))
            score += 14;
        if (targetType == "Bool")
            score -= 10;
        // Scale onto 0..12 to match AttributeRankingEngine and UnityMonoRuntimeDiscovery.
        return Math.Clamp((int)Math.Round(score / 9.0), 1, 12);
    }

    static string ReadAscii(byte* ptr, int maxLen)
    {
        int len = 0;
        while (len < maxLen && ptr[len] != 0) len++;
        return len == 0 ? "" : Encoding.UTF8.GetString(ptr, len);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool IsWow64Process(IntPtr hProcess, out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr VirtualAllocEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool VirtualFreeEx(IntPtr hProcess, IntPtr lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool WriteProcessMemory(IntPtr hProcess, IntPtr lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    static extern IntPtr GetProcAddress(IntPtr hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr CreateRemoteThread(IntPtr hProcess, IntPtr lpThreadAttributes, nuint dwStackSize, IntPtr lpStartAddress, IntPtr lpParameter, uint dwCreationFlags, out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetExitCodeThread(IntPtr hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetProcessTimes(IntPtr hProcess, out long creation, out long exit, out long kernel, out long user);
}
