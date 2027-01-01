using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using CheatL.Core.ThirdParty;

namespace CheatL.Core.Standalone;

public sealed record StandaloneFlingHelper(
    int CaveOffset,
    string Hex);

public sealed record StandaloneFlingCaveNode(
    string CaveName,
    string? RelocationParentCaveName,
    bool IsOptionalSibling,
    IReadOnlyList<ThirdPartyAobVariant> Variants,
    IReadOnlyList<StandaloneFlingHelper>? Helpers = null);

public sealed record StandaloneFlingCaveFamily(
    string FamilyRootName,
    string OwnerCaveName,
    IReadOnlyList<StandaloneFlingCaveNode> Nodes);

public sealed record StandaloneFlingChainBinding(
    int FamilyIndex,
    int SlotOffset,
    string ValueKind);

public sealed record StandaloneTrainerEntry(
    string Id,
    string Name,
    string Kind, // "aob_patch" | "aob_cave" | "pointer_scalar" | "fling_multi_switch" | "fling_cave_input" | "engine_field" | "third_party_switch"
    string HotkeyLabel = "",
    string MainKeyLabel = "",
    int HotkeyVk = 0,
    int MainKeyVk = 0,
    bool MainKeyShift = false,
    string ModuleName = "",
    string AobPattern = "",
    int PatchOffset = 0,
    string PatchHex = "",
    string CaveHex = "",
    int CaveReturnRelOffset = -1,
    ulong StaticOffset = 0,
    long[]? PointerOffsets = null,
    string ValueKind = "Int32",
    string TargetValue = "",
    string EngineFieldName = "",
    string EngineFieldType = "",
    IReadOnlyList<ThirdPartyAobVariant>? FlingVariants = null,
    int[]? CaveFamilyIndices = null,
    int SlotOffset = 0,
    ThirdPartyTrainerEntry? ThirdPartyEntry = null,
    IReadOnlyList<StandaloneFlingChainBinding>? CaveChainBindings = null)
{
    // Used only by the optional file table. Executable exports retain raw targets.
    [JsonIgnore] public double EditScale { get; init; } = 1;
    [JsonIgnore] public string EditUnit { get; init; } = "";
    [JsonIgnore]
    public bool SupportsSchemeA => Kind is "aob_patch" or "aob_cave" or "pointer_scalar" or "fling_multi_switch" or "fling_cave_input";
}

public sealed record StandaloneTrainerSpec(
    int FormatVersion,
    string Mode, // "standalone_native" | "portable_probe"
    string GameTitle,
    string ProcessName,
    string Subtitle,
    IReadOnlyList<StandaloneTrainerEntry> Entries,
    IReadOnlyList<StandaloneFlingCaveFamily>? CaveFamilies = null);

public sealed record StandaloneExportResult(
    bool Success,
    string Mode,
    string OutputPath,
    int ExportedCount,
    int SkippedCount,
    long PrimaryExeBytes,
    string Summary)
{
    public ExportManifest? Manifest { get; init; }
}

/// <summary>
/// Exports starred/common Cheat L items into either:
/// - Scheme A: single-file ~230 KiB native x64 Win32 .exe (zero .NET dependency, embedded CLMT overlay + CRC32)
/// - Scheme B: standalone portable folder pairing the sleek Win32 stub with engine\CheatL.GodotProbe.exe
///   so dynamic Godot/Unity/NativePE reflected items also run completely detached from TTC.
/// </summary>
public static class StandaloneTrainerExporter
{
    const uint OverlayMagic = 0x544D4C43u; // "CLMT"
    const int ResourceSpecId = 101;
    const int RtRcData = 10;
    const string EmbeddedStubResourceName = "CheatL.MiniTrainerStub.exe";

    static readonly Regex LeadingHotkeyPrefixRx = new(
        @"^(?:(?:Ctrl|Alt|Shift)\+\s*)?(?:数字键\s*[0-9/\*\-\+\.]|Num\s*[0-9/\*\-\+\.]|F1[0-2]|F[1-9])\s*[-–—:：]\s*",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static string CleanStandaloneDisplayName(string rawName)
    {
        if (string.IsNullOrWhiteSpace(rawName)) return rawName;
        string s = rawName.Trim();
        if (s.StartsWith("[FLiNG/PE]", StringComparison.OrdinalIgnoreCase)) s = s[10..].Trim();
        else if (s.StartsWith("[CT]", StringComparison.OrdinalIgnoreCase)) s = s[4..].Trim();
        if (s.StartsWith("推测：", StringComparison.Ordinal)) s = s[3..].Trim();
        s = LeadingHotkeyPrefixRx.Replace(s, "").Trim();
        return s.Length > 0 ? s : rawName.Trim();
    }

    static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        AllowDuplicateProperties = false,
        WriteIndented = false
    };

    // Han 2026-10-30 hotkey sequence: Numpad 1..9, /, *, -, ., then F1..F12;
    // main-keyboard toggle mirrors 1..9, /, Shift+8, -, ., then F1..F12.
    static readonly (string NumLabel, int NumVk, string MainLabel, int MainVk, bool MainShift)[] HotkeyTable =
    [
        ("Num 1", 0x61, "1", 0x31, false),
        ("Num 2", 0x62, "2", 0x32, false),
        ("Num 3", 0x63, "3", 0x33, false),
        ("Num 4", 0x64, "4", 0x34, false),
        ("Num 5", 0x65, "5", 0x35, false),
        ("Num 6", 0x66, "6", 0x36, false),
        ("Num 7", 0x67, "7", 0x37, false),
        ("Num 8", 0x68, "8", 0x38, false),
        ("Num 9", 0x69, "9", 0x39, false),
        ("Num /", 0x6F, "/", 0xBF, false),
        ("Num *", 0x6A, "Shift+8", 0x38, true),
        ("Num -", 0x6D, "-", 0xBD, false),
        ("Num .", 0x6E, ".", 0xBE, false),
        ("F1", 0x70, "F1", 0x70, false),
        ("F2", 0x71, "F2", 0x71, false),
        ("F3", 0x72, "F3", 0x72, false),
        ("F4", 0x73, "F4", 0x73, false),
        ("F5", 0x74, "F5", 0x74, false),
        ("F6", 0x75, "F6", 0x75, false),
        ("F7", 0x76, "F7", 0x76, false),
        ("F8", 0x77, "F8", 0x77, false),
        ("F9", 0x78, "F9", 0x78, false),
        ("F10", 0x79, "F10", 0x79, false),
        ("F11", 0x7A, "F11", 0x7A, false),
        ("F12", 0x7B, "F12", 0x7B, false),
    ];

    public static byte[] LoadEmbeddedStubBytes()
    {
        var asm = typeof(StandaloneTrainerExporter).Assembly;
        using var stream = asm.GetManifestResourceStream(EmbeddedStubResourceName)
            ?? throw new InvalidOperationException("找不到内嵌的独立修改器原生外壳资源 (CheatL.MiniTrainerStub.exe)。");
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    public static IReadOnlyList<StandaloneTrainerEntry> AssignHotkeys(IReadOnlyList<StandaloneTrainerEntry> rawEntries)
    {
        var assigned = new List<StandaloneTrainerEntry>(rawEntries.Count);
        for (int i = 0; i < rawEntries.Count; i++)
        {
            var e = rawEntries[i] with { Name = CleanStandaloneDisplayName(rawEntries[i].Name) };
            if (i < HotkeyTable.Length)
            {
                var hk = HotkeyTable[i];
                assigned.Add(e with
                {
                    HotkeyLabel = hk.NumLabel,
                    HotkeyVk = hk.NumVk,
                    MainKeyLabel = hk.MainLabel,
                    MainKeyVk = hk.MainVk,
                    MainKeyShift = hk.MainShift
                });
            }
            else
            {
                assigned.Add(e with { HotkeyLabel = $"#{i + 1}", MainKeyLabel = $"#{i + 1}", HotkeyVk = 0, MainKeyVk = 0 });
            }
        }
        return assigned;
    }

    static (IReadOnlyList<StandaloneTrainerEntry> NormalizedEntries, IReadOnlyList<StandaloneFlingCaveFamily>? CaveFamilies)
        PackDeduplicatedCaveFamilies(IReadOnlyList<StandaloneTrainerEntry> entries)
    {
        var families = new List<StandaloneFlingCaveFamily>();
        var familyIndexByKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var normalized = new List<StandaloneTrainerEntry>(entries.Count);

        foreach (var e in entries)
        {
            if (e.Kind == "fling_cave_input" && e.ThirdPartyEntry?.CaveInput is { FallbackChains.Count: > 0 } caveInput)
            {
                var indices = new List<int>(caveInput.FallbackChains.Count);
                var bindings = new List<StandaloneFlingChainBinding>(caveInput.FallbackChains.Count);
                foreach (var ch in caveInput.FallbackChains)
                {
                    var nodes = ch.Nodes.Select(n => new StandaloneFlingCaveNode(
                        CaveName: n.CaveName,
                        RelocationParentCaveName: n.RelocationParentCaveName,
                        IsOptionalSibling: n.IsOptionalSibling,
                        Variants: n.Variants,
                        Helpers: n.Helpers is { Count: > 0 } hs
                            ? hs.Select(h => new StandaloneFlingHelper(h.CaveOffset, BitConverter.ToString(h.Bytes).Replace("-", " "))).ToArray()
                            : null)).ToArray();
                    var candidateFamily = new StandaloneFlingCaveFamily(ch.FamilyRootName, ch.OwnerCaveName, nodes);
                    string fKey = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                        JsonSerializer.SerializeToUtf8Bytes(candidateFamily, JsonOptions)));
                    if (!familyIndexByKey.TryGetValue(fKey, out int idx))
                    {
                        idx = families.Count;
                        familyIndexByKey[fKey] = idx;
                        families.Add(candidateFamily);
                    }
                    indices.Add(idx);
                    bindings.Add(new StandaloneFlingChainBinding(idx, ch.SlotOffset, ch.ValueKind.ToString()));
                }
                int slotOff = e.SlotOffset > 0 ? e.SlotOffset : caveInput.FallbackChains[0].SlotOffset;
                normalized.Add(e with
                {
                    CaveFamilyIndices = indices.ToArray(),
                    SlotOffset = slotOff,
                    CaveChainBindings = bindings.ToArray()
                });
            }
            else
            {
                normalized.Add(e);
            }
        }

        return (normalized, families.Count > 0 ? families : null);
    }

    /// <summary>
    /// Scheme A: Exports a single standalone ~230 KiB native Win32 .exe (zero .NET dependency)
    /// containing all AOB patches, code caves, and static pointer-chain items.
    /// </summary>
    public static StandaloneExportResult ExportSchemeAExe(
        string gameTitle,
        string processName,
        IReadOnlyList<StandaloneTrainerEntry> entries,
        string outputExePath,
        string? subtitle = null,
        byte[]? stubOverride = null)
    {
        outputExePath = ExportManifest.Target(outputExePath, true);
        ValidateMetadata(gameTitle, processName, subtitle, entries);
        var nativeEntries = entries.Where(e => e.SupportsSchemeA).ToArray();
        int skipped = entries.Count - nativeEntries.Length;
        if (nativeEntries.Length == 0)
            return new(false, "SchemeA", outputExePath, 0, skipped, 0,
                "没有可用于单文件原生 EXE 的静态偏移/AOB/代码补丁项；动态引擎反射项请选择「方案 B（便携独立目录）」。");

        var assignedNative = AssignHotkeys(nativeEntries);
        var (packedEntries, caveFamilies) = PackDeduplicatedCaveFamilies(assignedNative);
        // Strip raw C# ThirdPartyEntry in Scheme A native spec (native stub uses FlingVariants + deduplicated CaveFamilies)
        var leanNative = packedEntries.Select(e => e with { ThirdPartyEntry = null }).ToArray();
        var spec = new StandaloneTrainerSpec(
            FormatVersion: 2,
            Mode: "standalone_native",
            GameTitle: string.IsNullOrWhiteSpace(gameTitle) ? "TTC 独立修改器" : gameTitle.Trim(),
            ProcessName: Path.GetFileName(processName?.Trim() ?? ""),
            Subtitle: string.IsNullOrWhiteSpace(subtitle) ? "由 TTC 生成 · 护肝优选（关闭自动 100% 无损还原）" : subtitle.Trim(),
            Entries: leanNative,
            CaveFamilies: caveFamilies);

        byte[] stub = stubOverride ?? LoadEmbeddedStubBytes();
        var manifest = WriteExeWithOverlay(stub, spec, outputExePath);
        long size = new FileInfo(outputExePath).Length;

        if (!TryReadEmbeddedOverlay(outputExePath, out var roundTrip) || roundTrip == null || roundTrip.Entries.Count != nativeEntries.Length
            || !manifest.Matches(outputExePath))
            throw new IOException("导出后自检校验失败：嵌入配置回读不一致。");

        string skipNote = skipped > 0 ? $"（另有 {skipped} 项动态引擎反射项需用方案 B 导出）" : "";
        return new(
            true,
            "SchemeA",
            outputExePath,
            nativeEntries.Length,
            skipped,
            size,
            $"方案 A 导出成功：{Path.GetFileName(outputExePath)}（{size / 1024.0:F1} KiB，零 .NET 依赖，含 {nativeEntries.Length} 项）{skipNote}") { Manifest = manifest };
    }

    /// <summary>
    /// Scheme B: Exports a self-contained portable directory with the native Win32 trainer frontend
    /// + trainer-spec.json + engine\CheatL.GodotProbe.exe & minimal probe runtime DLLs so dynamic
    /// Godot / Unity / NativePE reflection items also work completely detached from TTC.
    /// </summary>
    public static StandaloneExportResult ExportSchemeBPortableFolder(
        string gameTitle,
        string processName,
        IReadOnlyList<StandaloneTrainerEntry> entries,
        string outputDirectory,
        string probeSourceDirectory,
        string? subtitle = null,
        byte[]? stubOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        if (entries.Count == 0)
            return new(false, "SchemeB", outputDirectory, 0, 0, 0, "没有选中的常用项可供导出。");

        Directory.CreateDirectory(outputDirectory);
        var assigned = AssignHotkeys(entries);
        var (packedEntries, caveFamilies) = PackDeduplicatedCaveFamilies(assigned);
        var spec = new StandaloneTrainerSpec(
            FormatVersion: 2,
            Mode: "portable_probe",
            GameTitle: string.IsNullOrWhiteSpace(gameTitle) ? "TTC 独立修改器" : gameTitle.Trim(),
            ProcessName: Path.GetFileName(processName?.Trim() ?? ""),
            Subtitle: string.IsNullOrWhiteSpace(subtitle) ? "由 TTC 生成 · 便携独立版（动态反射 + AOB）" : subtitle.Trim(),
            Entries: packedEntries,
            CaveFamilies: caveFamilies);

        string safeExeName = SanitizeFileName(spec.GameTitle) + "-TTC独立修改器.exe";
        string exePath = Path.Combine(outputDirectory, safeExeName);
        byte[] stub = stubOverride ?? LoadEmbeddedStubBytes();
        // Embed lean native spec inside standard PE RT_RCDATA resource (with FlingVariants + deduplicated CaveFamilies,
        // without raw C# ThirdPartyEntry), while writing full trainer-spec.json for CheatL.GodotProbe.exe!
        var leanOverlaySpec = spec with { Entries = packedEntries.Select(e => e with { ThirdPartyEntry = null }).ToArray() };
        WriteExeWithOverlay(stub, leanOverlaySpec, exePath);

        string specPath = Path.Combine(outputDirectory, "trainer-spec.json");
        File.WriteAllText(specPath, JsonSerializer.Serialize(spec, new JsonSerializerOptions(JsonOptions) { WriteIndented = true }), Encoding.UTF8);

        int copiedEngineFiles = 0;
        string engineDir = Path.Combine(outputDirectory, "engine");
        string effectiveProbeDir = probeSourceDirectory;
        if (!string.IsNullOrWhiteSpace(probeSourceDirectory)
            && !File.Exists(Path.Combine(probeSourceDirectory, "CheatL.GodotProbe.exe"))
            && File.Exists(Path.Combine(probeSourceDirectory, "engine", "CheatL.GodotProbe.exe")))
        {
            effectiveProbeDir = Path.Combine(probeSourceDirectory, "engine");
        }
        if (!string.IsNullOrWhiteSpace(effectiveProbeDir) && Directory.Exists(effectiveProbeDir))
        {
            Directory.CreateDirectory(engineDir);
            string fullSrcDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(effectiveProbeDir));
            string fullEngineDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(engineDir));
            bool sameEngineDir = string.Equals(fullSrcDir, fullEngineDir, StringComparison.OrdinalIgnoreCase);
            string[] probePatterns =
            [
                "CheatL.GodotProbe.*",
                "*.dll"
            ];
            var copiedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (!sameEngineDir)
            {
                foreach (string pat in probePatterns)
                {
                    foreach (string srcFile in Directory.EnumerateFiles(effectiveProbeDir, pat, SearchOption.TopDirectoryOnly))
                    {
                        if ((File.GetAttributes(srcFile) & FileAttributes.ReparsePoint) != 0)
                            continue;
                        string fileName = Path.GetFileName(srcFile);
                        if (fileName.StartsWith("CheatL.Desktop.", StringComparison.OrdinalIgnoreCase)
                            || fileName.StartsWith("CheatL.Assistant.", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".pdb", StringComparison.OrdinalIgnoreCase)
                            || fileName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (!copiedNames.Add(fileName)) continue;
                        string dstFile = Path.Combine(engineDir, fileName);
                        if (string.Equals(Path.GetFullPath(srcFile), Path.GetFullPath(dstFile), StringComparison.OrdinalIgnoreCase))
                            continue;
                        File.Copy(srcFile, dstFile, overwrite: true);
                        copiedEngineFiles++;
                    }
                }
            }
            string runtimesSrc = Path.Combine(effectiveProbeDir, "runtimes");
            if (Directory.Exists(runtimesSrc) && (File.GetAttributes(runtimesSrc) & FileAttributes.ReparsePoint) == 0)
            {
                CopyDirectory(runtimesSrc, Path.Combine(engineDir, "runtimes"));
            }
        }

        string readmePath = Path.Combine(outputDirectory, "使用说明.txt");
        var sb = new StringBuilder();
        sb.AppendLine($"{spec.GameTitle} · 独立修改器（由 Cheat L 生成）");
        sb.AppendLine($"目标进程：{spec.ProcessName}");
        sb.AppendLine("热键顺序：小键盘 1~9、/、*、-、.，随后 F1~F12；勾选「主键盘模式」后 * 为 Shift+8；Ctrl+F8 全部关闭。");
        sb.AppendLine("退出或关闭开关时，所有代码补丁将 100% 自动无损还原原字节。");
        sb.AppendLine();
        sb.AppendLine("已包含功能：");
        foreach (var item in assigned)
            sb.AppendLine($"  [{item.HotkeyLabel} / 主键盘 {item.MainKeyLabel}] {item.Name} ({item.Kind})");
        File.WriteAllText(readmePath, sb.ToString(), Encoding.UTF8);

        long exeSize = new FileInfo(exePath).Length;
        return new(
            true,
            "SchemeB",
            outputDirectory,
            assigned.Count,
            0,
            exeSize,
            $"方案 B 便携目录导出成功：{outputDirectory}（主程序 {exeSize / 1024.0:F1} KiB，含 {assigned.Count} 项，同步探针组件 {copiedEngineFiles} 个文件）。");
    }

    public static bool TryReadEmbeddedOverlay(string exePath, out StandaloneTrainerSpec? spec)
    {
        spec = null;
        if (!File.Exists(exePath)) return false;

        try
        {
            // 1. Primary: read standard Win32 PE RT_RCDATA resource #101 (no EOF overlay!)
            if (OperatingSystem.IsWindows() && TryReadResourcePayload(exePath, out byte[]? resPayload) && resPayload is { Length: >= 8 })
            {
                uint magic = BinaryPrimitives.ReadUInt32LittleEndian(resPayload.AsSpan(0, 4));
                uint expectedCrc = BinaryPrimitives.ReadUInt32LittleEndian(resPayload.AsSpan(4, 4));
                var jsonSpan = resPayload.AsSpan(8);
                if (magic == OverlayMagic && ComputeCrc32(jsonSpan) == expectedCrc)
                {
                    try
                    {
                        spec = JsonSerializer.Deserialize<StandaloneTrainerSpec>(jsonSpan, JsonOptions);
                        if (spec != null)
                        {
                            ValidateMetadata(spec.GameTitle, spec.ProcessName, spec.Subtitle, spec.Entries);
                            return true;
                        }
                    }
                    catch (JsonException) { }
                }
                // A damaged primary resource cannot be rescued by appending an unrelated trailer.
                return false;
            }

            // 2. Fallback: legacy EOF trailer format
            using var fs = File.OpenRead(exePath);
            if (fs.Length < 12) return false;
            fs.Seek(-12, SeekOrigin.End);
            Span<byte> trailer = stackalloc byte[12];
            fs.ReadExactly(trailer);

            uint jsonLen = BinaryPrimitives.ReadUInt32LittleEndian(trailer[..4]);
            uint expectedEofCrc = BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(4, 4));
            uint eofMagic = BinaryPrimitives.ReadUInt32LittleEndian(trailer.Slice(8, 4));
            if (eofMagic != OverlayMagic || jsonLen == 0 || jsonLen > 8 * 1024 * 1024 - 8 || fs.Length < jsonLen + 12)
                return false;

            byte[] jsonBytes = new byte[jsonLen];
            fs.Seek(-(long)jsonLen - 12, SeekOrigin.End);
            fs.ReadExactly(jsonBytes);
            if (ComputeCrc32(jsonBytes) != expectedEofCrc) return false;

            spec = JsonSerializer.Deserialize<StandaloneTrainerSpec>(jsonBytes, JsonOptions);
            if (spec == null) return false;
            ValidateMetadata(spec.GameTitle, spec.ProcessName, spec.Subtitle, spec.Entries);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException or UnauthorizedAccessException or EndOfStreamException)
        {
            spec = null;
            return false;
        }
    }

    static void ValidateMetadata(string? title, string? process, string? note, IReadOnlyList<StandaloneTrainerEntry> entries)
    {
        static bool Valid(string? s, int max) => s != null && s.Length <= max && !s.Any(char.IsControl)
            && !s.EnumerateRunes().Any(r => r == Rune.ReplacementChar ||
                Rune.GetUnicodeCategory(r) is System.Globalization.UnicodeCategory.Format
                    or System.Globalization.UnicodeCategory.LineSeparator or System.Globalization.UnicodeCategory.ParagraphSeparator);
        if (!Valid(title, 256) || !Valid(process, 260) || process!.IndexOfAny(['/', '\\', ':', '*','?', '"','<','>','|']) >= 0
            || process is "." or ".." || !Valid(note ?? "", 512) || entries == null || entries.Count > 4096 ||
            entries.Any(e => e == null || !Valid(e.Name, 256) || string.IsNullOrWhiteSpace(e.Name) ||
                !Valid(e.Id, 512) || string.IsNullOrWhiteSpace(e.Id) || !Valid(e.Kind, 64)))
            throw new InvalidDataException("导出标题、进程名、说明或条目元数据无效。");
    }

    static ExportManifest WriteExeWithOverlay(byte[] stubBytes, StandaloneTrainerSpec spec, string outputExePath)
    {
        const int MaxOverlayJsonBytes = 8 * 1024 * 1024 - 8;
        string fullOut = ExportManifest.Target(outputExePath, true);
        string? dir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        byte[] jsonBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(spec, JsonOptions));
        if (jsonBytes.Length > MaxOverlayJsonBytes)
            throw new InvalidOperationException($"独立修改器配置体积超出 8 MiB 上限（{jsonBytes.Length:N0} 字节），请精简导出条目。");
        uint crc = ComputeCrc32(jsonBytes);

        string tempPath = Path.Combine(dir ?? ".", $".export-{Guid.NewGuid():N}.tmp");
        ExportManifest CommitVerified()
        {
            if (!TryReadEmbeddedOverlay(tempPath, out var actual) || actual == null ||
                !JsonSerializer.SerializeToUtf8Bytes(actual, JsonOptions).AsSpan().SequenceEqual(jsonBytes))
                throw new InvalidDataException("暂存文件配置回读校验失败。");
            var manifest = ExportManifest.Measure(tempPath, true, spec.Entries.Count, spec.GameTitle, spec.Subtitle, jsonBytes);
            File.Move(tempPath, ExportManifest.Target(fullOut, true), overwrite: true);
            return manifest;
        }
        try
        {
            // Prefer standard Win32 PE RT_RCDATA resource #101 (zero trailing EOF overlay, clean PE integrity)
            if (OperatingSystem.IsWindows())
            {
                File.WriteAllBytes(tempPath, stubBytes);
                var payload = new byte[8 + jsonBytes.Length];
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(0, 4), OverlayMagic);
                BinaryPrimitives.WriteUInt32LittleEndian(payload.AsSpan(4, 4), crc);
                Buffer.BlockCopy(jsonBytes, 0, payload, 8, jsonBytes.Length);

                nint hUpdate = BeginUpdateResourceW(tempPath, false);
                if (hUpdate != 0)
                {
                    bool updated = UpdateResourceW(hUpdate, (nint)RtRcData, (nint)ResourceSpecId, 0x0409, payload, (uint)payload.Length);
                    bool committed = EndUpdateResourceW(hUpdate, !updated);
                    if (updated && committed)
                    {
                        return CommitVerified();
                    }
                }
            }

            // Non-Windows or non-PE synthetic stub override fallback: legacy EOF trailer
            Span<byte> trailer = stackalloc byte[12];
            BinaryPrimitives.WriteUInt32LittleEndian(trailer[..4], (uint)jsonBytes.Length);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(4, 4), crc);
            BinaryPrimitives.WriteUInt32LittleEndian(trailer.Slice(8, 4), OverlayMagic);

            using (var fs = File.Create(tempPath))
            {
                fs.Write(stubBytes, 0, stubBytes.Length);
                fs.Write(jsonBytes, 0, jsonBytes.Length);
                fs.Write(trailer);
            }
            return CommitVerified();
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { }
            }
        }
    }

    static bool TryReadResourcePayload(string exePath, out byte[]? payload)
    {
        payload = null;
        const uint LOAD_LIBRARY_AS_DATAFILE = 0x00000002;
        nint hMod = LoadLibraryExW(exePath, 0, LOAD_LIBRARY_AS_DATAFILE);
        if (hMod == 0) return false;
        try
        {
            nint hRes = FindResourceW(hMod, (nint)ResourceSpecId, (nint)RtRcData);
            if (hRes == 0) return false;
            uint sz = SizeofResource(hMod, hRes);
            if (sz < 8 || sz > 8 * 1024 * 1024) return false;
            nint hLoad = LoadResource(hMod, hRes);
            if (hLoad == 0) return false;
            nint ptr = LockResource(hLoad);
            if (ptr == 0) return false;
            payload = new byte[sz];
            Marshal.Copy(ptr, payload, 0, (int)sz);
            return true;
        }
        finally
        {
            FreeLibrary(hMod);
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint BeginUpdateResourceW(string fileName, [MarshalAs(UnmanagedType.Bool)] bool deleteExistingResources);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool UpdateResourceW(nint hUpdate, nint type, nint name, ushort language, byte[] data, uint cb);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool EndUpdateResourceW(nint hUpdate, [MarshalAs(UnmanagedType.Bool)] bool discard);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint LoadLibraryExW(string fileName, nint hFile, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint FindResourceW(nint hModule, nint name, nint type);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint SizeofResource(nint hModule, nint hResInfo);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint LoadResource(nint hModule, nint hResInfo);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern nint LockResource(nint hResData);
    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool FreeLibrary(nint hModule);

    static uint ComputeCrc32(ReadOnlySpan<byte> data)
    {
        uint crc = 0xFFFFFFFFu;
        for (int i = 0; i < data.Length; i++)
        {
            crc ^= data[i];
            for (int b = 0; b < 8; b++)
            {
                uint mask = unchecked((uint)-(int)(crc & 1u));
                crc = (crc >> 1) ^ (0xEDB88320u & mask);
            }
        }
        return ~crc;
    }

    static readonly HashSet<string> ReservedWindowsNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    public static string SanitizeFileName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "CheatL-MiniTrainer";
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(Math.Min(name.Length, 120));
        foreach (char c in name)
        {
            if (sb.Length >= 120) break;
            sb.Append(Array.IndexOf(invalid, c) >= 0 || c == '/' || c == '\\' || char.IsControl(c) ? '_' : c);
        }
        string res = sb.ToString().Trim(' ', '.');
        while (res.Contains("..", StringComparison.Ordinal))
            res = res.Replace("..", "_", StringComparison.Ordinal);
        res = res.Trim(' ', '.');
        if (res.Length == 0 || !res.Any(c => c != '_'))
            return "CheatL-MiniTrainer";
        int dot = res.IndexOf('.');
        string stem = dot >= 0 ? res[..dot] : res;
        if (ReservedWindowsNames.Contains(stem))
            res = "_" + res;
        return res;
    }

    static void CopyDirectory(string sourceDir, string destDir)
    {
        string fullSrc = Path.TrimEndingDirectorySeparator(Path.GetFullPath(sourceDir));
        string fullDst = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destDir));
        if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase)
            || fullDst.StartsWith(fullSrc + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return;
        if ((File.GetAttributes(fullSrc) & FileAttributes.ReparsePoint) != 0)
            return;
        Directory.CreateDirectory(fullDst);
        foreach (string file in Directory.EnumerateFiles(fullSrc))
        {
            if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0)
                continue;
            File.Copy(file, Path.Combine(fullDst, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string sub in Directory.EnumerateDirectories(fullSrc))
        {
            if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0)
                continue;
            CopyDirectory(sub, Path.Combine(fullDst, Path.GetFileName(sub)));
        }
    }
}
