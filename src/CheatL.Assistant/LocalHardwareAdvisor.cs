using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace CheatL.Assistant;

public sealed record HardwareSnapshot(
    string PrimaryGpuName,
    long PrimaryGpuVramMb,
    bool HasDiscreteGpu,
    long TotalRamMb,
    long AvailableRamMb,
    int LogicalCores);

public sealed record HardwareTierRecommendation(
    LocalAiTier RecommendedTier,
    bool UsePureCpu,
    string SummaryZh,
    string ReasonZh,
    HardwareSnapshot Hardware);

/// <summary>
/// Zero-dependency, instant (&lt;5 ms) hardware profiler for adaptive local 3B/7B/T0 tier selection.
/// Reads true 64-bit GPU VRAM from the Windows display class registry (avoiding WMI's 4 GB uint32 cap)
/// and physical RAM via <c>GlobalMemoryStatusEx</c>. Thresholds are calibrated from real 2026-12-18
/// pure-CPU vs GPU benchmarks (3B: 3.2 GB / 1.2s GPU / 8.2s CPU; 7B: 6.3 GB / 1.8s GPU / 16.9s CPU).
/// </summary>
public static class LocalHardwareAdvisor
{
    const string DisplayClassRegPath = @"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}";

    static readonly string[] VirtualAdapterHints =
    [
        "microsoft basic display",
        "microsoft remote display",
        "parsec virtual",
        "citrix",
        "vmware",
        "virtualbox",
        "rdpdd",
        "luminoncore",
        "oray",
        "todesk",
        "sunlogin"
    ];

    static readonly string[] IntegratedGpuHints =
    [
        "intel(r) uhd",
        "intel(r) hd graphics",
        "intel(r) iris",
        "intel(r) graphics",
        "amd radeon(tm) graphics",
        "amd radeon(tm) vega",
        "radeon(tm) 780m",
        "radeon(tm) 680m",
        "radeon(tm) 890m"
    ];

    static HardwareSnapshot? cachedSnapshot;

    public static HardwareSnapshot DetectCurrentHardware(bool forceRefresh = false)
    {
        if (!forceRefresh && cachedSnapshot is { } cached)
            return cached;

        var (totalRamMb, availRamMb) = ReadMemoryStatusMb();
        int cores = Math.Max(1, Environment.ProcessorCount);
        var (gpuName, gpuVramMb, discrete) = ReadBestGpuFromRegistry();
        var snap = new HardwareSnapshot(gpuName, gpuVramMb, discrete, totalRamMb, availRamMb, cores);
        cachedSnapshot = snap;
        return snap;
    }

    public static HardwareTierRecommendation Recommend(HardwareSnapshot? snapshot = null)
    {
        var hw = snapshot ?? DetectCurrentHardware();
        string ramStr = $"{Math.Round(hw.TotalRamMb / 1024.0, 0):0} GB RAM";
        string gpuStr = string.IsNullOrWhiteSpace(hw.PrimaryGpuName)
            ? "未检测到独显"
            : $"{hw.PrimaryGpuName} ({Math.Round(hw.PrimaryGpuVramMb / 1024.0, 1):0.0} GB)";
        string hwSummary = $"{gpuStr} · {ramStr} · {hw.LogicalCores} 线程";

        // Tier 1: High-spec discrete GPU (>= 8 GB VRAM class) -> 7B GPU (~1.8s, 6.3 GB VRAM)
        if (hw.HasDiscreteGpu && hw.PrimaryGpuVramMb >= 7500 && hw.TotalRamMb >= 12000)
        {
            return new(
                LocalAiTier.Enhanced7B,
                UsePureCpu: false,
                SummaryZh: $"{hwSummary} → 推荐 7B 独显增强档",
                ReasonZh: "检测到 ≥8 GB 独立显存，可运行 7B 增强档（模型文件 4.7 GB）。",
                Hardware: hw);
        }

        // Tier 2: Mid-spec discrete GPU (4–7.9 GB VRAM, e.g. GTX 1060 6GB / RTX 3050 4GB) -> 3B GPU (~1.2s, 3.2 GB VRAM)
        if (hw.HasDiscreteGpu && hw.PrimaryGpuVramMb >= 3800 && hw.TotalRamMb >= 8000)
        {
            return new(
                LocalAiTier.Light3B,
                UsePureCpu: false,
                SummaryZh: $"{hwSummary} → 推荐 3B 独显均衡档",
                ReasonZh: "检测到 4–7 GB 独立显存，推荐 3B 独显档（模型文件 1.9 GB）。",
                Hardware: hw);
        }

        // Tier 3: Integrated / low-VRAM GPU with >= 16 GB RAM & >= 8 threads -> 3B Pure CPU async (num_gpu=0, ~8s, 3.2 GB RAM)
        if (hw.TotalRamMb >= 14000 && hw.LogicalCores >= 8)
        {
            return new(
                LocalAiTier.Light3B,
                UsePureCpu: true,
                SummaryZh: $"{hwSummary} → 推荐 3B 纯 CPU 异步档",
                ReasonZh: "无 ≥4 GB 独显但内存与多核充裕，自动启用 3B 纯 CPU 模式（num_gpu=0，不占显存，后台异步，响应较慢）。",
                Hardware: hw);
        }

        // Tier 4: Low-spec / thin laptop (< 14 GB RAM or < 8 threads without >=4 GB discrete GPU) -> T0 Zero-Model directly
        return new(
            LocalAiTier.ZeroModelT0,
            UsePureCpu: true,
            SummaryZh: $"{hwSummary} → 推荐原版 T0（不加载模型）",
            ReasonZh: "未检测到 ≥4 GB 独显且内存或核数较紧凑，直接以原版 T0（四库先验 + 确定性规则，0 显存）运行；识别、修改、类 CE 与存档功能不受影响。",
            Hardware: hw);
    }

    /// <summary>
    /// Determine whether a manually chosen tier should force pure-CPU mode (<c>num_gpu=0</c>) on this hardware
    /// to avoid GPU OOM crashes on integrated or small-VRAM cards.
    /// </summary>
    public static bool ShouldForcePureCpuForTier(LocalAiTier tier, HardwareSnapshot? snapshot = null)
    {
        var hw = snapshot ?? DetectCurrentHardware();
        return tier switch
        {
            LocalAiTier.Enhanced7B => !(hw.HasDiscreteGpu && hw.PrimaryGpuVramMb >= 7000),
            LocalAiTier.Light3B => !(hw.HasDiscreteGpu && hw.PrimaryGpuVramMb >= 3600),
            _ => true
        };
    }

    internal static bool IsVirtualAdapter(string name)
    {
        string lower = name.ToLowerInvariant();
        return VirtualAdapterHints.Any(h => lower.Contains(h, StringComparison.Ordinal));
    }

    internal static bool LooksDiscreteGpu(string name, long vramMb)
    {
        if (string.IsNullOrWhiteSpace(name) || IsVirtualAdapter(name)) return false;
        string lower = name.ToLowerInvariant();
        if (IntegratedGpuHints.Any(h => lower.Contains(h, StringComparison.Ordinal)))
            return false;
        if (lower.Contains("nvidia", StringComparison.Ordinal)
            || lower.Contains("geforce", StringComparison.Ordinal)
            || lower.Contains("rtx", StringComparison.Ordinal)
            || lower.Contains("gtx", StringComparison.Ordinal)
            || lower.Contains("quadro", StringComparison.Ordinal)
            || lower.Contains("radeon rx", StringComparison.Ordinal)
            || lower.Contains("radeon pro", StringComparison.Ordinal)
            || lower.Contains("intel(r) arc", StringComparison.Ordinal))
            return true;
        return vramMb >= 2048;
    }

    static (string Name, long VramMb, bool Discrete) ReadBestGpuFromRegistry()
    {
        if (!OperatingSystem.IsWindows()) return ("", 0, false);
        string bestName = "";
        long bestVramMb = 0;
        bool bestDiscrete = false;
        try
        {
            using var classKey = Registry.LocalMachine.OpenSubKey(DisplayClassRegPath, writable: false);
            if (classKey == null) return ("", 0, false);
            foreach (string subName in classKey.GetSubKeyNames())
            {
                if (subName.Length != 4 || !subName.All(char.IsAsciiDigit)) continue;
                try
                {
                    using var sub = classKey.OpenSubKey(subName, writable: false);
                    if (sub == null) continue;
                    string desc = (sub.GetValue("DriverDesc") as string)?.Trim() ?? "";
                    if (string.IsNullOrEmpty(desc) || IsVirtualAdapter(desc)) continue;

                    long bytes = 0;
                    object? qw = sub.GetValue("HardwareInformation.qwMemorySize");
                    if (qw is long l && l > 0) bytes = l;
                    else if (qw is ulong ul && ul > 0) bytes = (long)Math.Min(ul, (ulong)long.MaxValue);
                    else
                    {
                        object? dw = sub.GetValue("HardwareInformation.MemorySize");
                        if (dw is byte[] raw && raw.Length >= 4) bytes = BitConverter.ToUInt32(raw, 0);
                        else if (dw is int i && i != 0) bytes = unchecked((uint)i);
                        else if (dw is long l2 && l2 > 0) bytes = l2;
                    }

                    long vramMb = bytes / (1024L * 1024L);
                    bool discrete = LooksDiscreteGpu(desc, vramMb);
                    bool better = (discrete && !bestDiscrete)
                        || (discrete == bestDiscrete && vramMb > bestVramMb)
                        || (string.IsNullOrEmpty(bestName));
                    if (better)
                    {
                        bestName = desc;
                        bestVramMb = vramMb;
                        bestDiscrete = discrete;
                    }
                }
                catch { /* Skip unreadable adapter subkey */ }
            }
        }
        catch { /* Fail closed to 0 VRAM */ }
        return (bestName, bestVramMb, bestDiscrete);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    static (long TotalMb, long AvailMb) ReadMemoryStatusMb()
    {
        if (!OperatingSystem.IsWindows())
            return (16384, 8192);
        try
        {
            var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
            if (GlobalMemoryStatusEx(ref mem))
                return ((long)(mem.ullTotalPhys / (1024UL * 1024UL)), (long)(mem.ullAvailPhys / (1024UL * 1024UL)));
        }
        catch { }
        return (0, 0);
    }
}
