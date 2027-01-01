using System.Buffers.Binary;
using CheatL.Core.DataTables;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

/// <summary>
/// A lightweight, read-only numeric fingerprint of a single data-table record (e.g. one [item] or [char] block)
/// used to locate live struct instances in memory without waiting for values to change.
/// </summary>
public sealed record BlueprintRecordFingerprint(
    int RecordIndex,
    string RecordName,
    IReadOnlyDictionary<string, long> IntegerFields);

/// <summary>
/// Generic read-only dynamic pointer / indexed-array resolver for active equipped sub-objects
/// (e.g. player->activeWeapon->clip, or player->ammoArray[player->activeWeapon->ammoType]).
/// Re-resolves on every read, write, and lock tick so switching weapons/items automatically tracks the live target.
/// </summary>
public sealed record DynamicAddressResolver(
    ulong PointerSlotAddress,
    int PointerWidthBytes,
    int MemberOffset,
    ulong GuardModuleBase = 0,
    ulong GuardModuleEnd = 0,
    ulong ArrayBaseAddress = 0,
    int ArrayCount = 0,
    int ElementSize = 4,
    int? MinValidInt32 = null,
    int? MaxValidInt32 = null,
    IReadOnlyList<long>? MultiLevelOffsets = null)
{
    public bool TryResolve(IMemorySource memory, out ulong resolvedAddress)
    {
        resolvedAddress = 0;
        if (!memory.IsAlive || PointerSlotAddress < 0x10000UL) return false;
        int ptrWidth = PointerWidthBytes == 8 ? 8 : 4;
        var pbuf = new byte[ptrWidth];

        if (MultiLevelOffsets is { Count: > 0 } chain)
        {
            ulong addressLimit = ptrWidth == 4 ? 0x1_0000_0000UL : 0x00007FFFFFFFFFFFUL;
            ulong cur = PointerSlotAddress;
            for (int i = 0; i < chain.Count; i++)
            {
                if (cur < 0x10000UL || cur >= addressLimit || !memory.Read(cur, pbuf, ptrWidth))
                    return false;
                ulong deref = ptrWidth == 4
                    ? BinaryPrimitives.ReadUInt32LittleEndian(pbuf)
                    : BinaryPrimitives.ReadUInt64LittleEndian(pbuf);
                if (deref < 0x10000UL || deref >= addressLimit) return false;
                long off = chain[i];
                if (off == long.MinValue) return false;
                ulong next;
                if (off >= 0)
                {
                    ulong uOff = (ulong)off;
                    if (deref > addressLimit - uOff) return false;
                    next = deref + uOff;
                }
                else
                {
                    ulong uNeg = (ulong)(-off);
                    if (deref < uNeg) return false;
                    next = deref - uNeg;
                }
                if (next < 0x10000UL || next >= addressLimit) return false;
                cur = next;
            }
            resolvedAddress = cur;
            return true;
        }

        if (!memory.Read(PointerSlotAddress, pbuf, ptrWidth))
            return false;
        ulong subObj = ptrWidth == 4
            ? BinaryPrimitives.ReadUInt32LittleEndian(pbuf)
            : BinaryPrimitives.ReadUInt64LittleEndian(pbuf);
        if (subObj < 0x10000UL || (subObj & (ulong)(ptrWidth - 1)) != 0)
            return false;

        if (GuardModuleBase != 0 && GuardModuleEnd > GuardModuleBase)
        {
            if (!memory.Read(subObj, pbuf, ptrWidth))
                return false;
            ulong subVptr = ptrWidth == 4
                ? BinaryPrimitives.ReadUInt32LittleEndian(pbuf)
                : BinaryPrimitives.ReadUInt64LittleEndian(pbuf);
            if (subVptr < GuardModuleBase || subVptr >= GuardModuleEnd)
                return false;
        }

        if (MemberOffset < 0)
            return false;

        if (ArrayCount > 0 && ArrayBaseAddress >= 0x10000UL)
        {
            if (subObj > ulong.MaxValue - (ulong)MemberOffset)
                return false;
            var idxBuf = new byte[4];
            if (!memory.Read(subObj + (ulong)MemberOffset, idxBuf, 4))
                return false;
            int idx = BinaryPrimitives.ReadInt32LittleEndian(idxBuf);
            if (idx < 0 || idx >= ArrayCount)
                return false;
            ulong elemOffset = (ulong)(uint)idx * (ulong)Math.Max(1, ElementSize);
            if (ArrayBaseAddress > ulong.MaxValue - elemOffset)
                return false;
            resolvedAddress = ArrayBaseAddress + elemOffset;
        }
        else
        {
            if (subObj > ulong.MaxValue - (ulong)MemberOffset)
                return false;
            resolvedAddress = subObj + (ulong)MemberOffset;
        }
        if (resolvedAddress < 0x10000UL)
            return false;

        if (MinValidInt32.HasValue || MaxValidInt32.HasValue)
        {
            var valBuf = new byte[4];
            if (!memory.Read(resolvedAddress, valBuf, 4))
                return false;
            int val = BinaryPrimitives.ReadInt32LittleEndian(valBuf);
            if (MinValidInt32.HasValue && val < MinValidInt32.Value) return false;
            if (MaxValidInt32.HasValue && val > MaxValidInt32.Value) return false;
        }

        return true;
    }
}

/// <summary>
/// A concrete live-memory field slot bound to an official native field name from a recovered struct blueprint.
/// </summary>
public sealed record BoundBlueprintField(
    string FieldName,
    string Category,
    int OffsetBytes,
    ulong Address,
    NumberKind Kind,
    string CurrentValue,
    bool IsLikelyGameplay,
    bool IsLikelyInternalNoise,
    ulong? GuardVptrAddress = null,
    ulong? ExpectedVftable = null,
    DynamicAddressResolver? DynamicResolver = null);

/// <summary>
/// A live struct instance (and optional array stride) located in process memory matching a recovered blueprint.
/// </summary>
public sealed record BoundBlueprintInstance(
    string BlueprintId,
    string BlueprintLabel,
    string InstanceLabel,
    ulong BaseAddress,
    int? ArrayStrideBytes,
    int MatchedFieldCount,
    int FingerprintOverlapCount,
    string Evidence,
    IReadOnlyList<BoundBlueprintField> Fields,
    int? RecordIndex = null);

/// <summary>
/// Read-only live-memory instance binder for <see cref="NativeStructBlueprint"/> layouts plus generic
/// arithmetic-progression (framebuffer/tile/scroll-table) noise suppression. Zero memory writes.
/// </summary>
public static class NativeBlueprintInstanceFinder
{
    const int ChunkBytes = 256 * 1024;
    const int MaxInstancesPerBlueprint = 16;
    const ulong MaxScanBytes = 512UL * 1024 * 1024;

    /// <summary>
    /// A live writable global scalar (such as party gold/currency) discovered automatically by cross-referencing
    /// the game's most recent save file (structured or decompressed binary stream) with live process memory.
    /// </summary>
    public sealed record SaveCorroboratedLiveScalar(
        string Label,
        ulong Address,
        NumberKind Kind,
        string CurrentValue,
        string Evidence);

    static readonly HashSet<string> ConfigLikeExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cfg", ".ini", ".conf", ".log", ".txt"
    };

    static readonly HashSet<long> CommonResolutionOrNoiseScalars =
    [
        480, 600, 640, 720, 768, 800, 900, 1024, 1080, 1280, 1440, 1600, 1920, 2048, 2160, 2560, 3840, 4096
    ];

    static readonly HashSet<string> ExplicitSaveExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sav", ".save", ".rpgsave", ".rmmzsave", ".gvas", ".dat", ".sqlite", ".sqlite3", ".db"
    };

    static readonly string[] SettingsLikeFileStems =
    [
        "settings", "options", "config", "prefs", "preferences", "graphics", "video", "audio",
        "sound", "controls", "keybind", "keybindings", "input", "manifest", "cache", "telemetry",
        "achievements", "steam_autocloud", "crash", "debug", "readme", "license", "uninstall", "system",
        "runtimeinitializeonloads", "scriptingassemblies", "boot", "globalgamemanagers", "mscorlib"
    ];

    static readonly HashSet<string> SaveFolderNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "saves", "saved", "savedata", "savegames", "remote", "local", "profile", "profiles"
    };

    static bool IsSettingsLikeFileName(string path)
    {
        string stem = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(stem)) return false;
        string low = stem.ToLowerInvariant();
        foreach (string s in SettingsLikeFileStems)
        {
            if (low.Equals(s, StringComparison.Ordinal)
                || low.StartsWith(s + "_", StringComparison.Ordinal)
                || low.StartsWith(s + "-", StringComparison.Ordinal)
                || low.EndsWith("_" + s, StringComparison.Ordinal)
                || low.EndsWith("-" + s, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Orders discovered save candidates so real game save files (explicit save extensions or non-config >= 256 B,
    /// deprioritizing settings/options/graphics files) come first by recency. Strictly read-only.
    /// </summary>
    public static IReadOnlyList<string> RankSaveCandidates(IReadOnlyList<string> candidates)
    {
        if (candidates.Count == 0) return [];
        var existing = new List<(string Path, int Order, bool IsConfigLike, bool IsSettingsLike, bool IsExplicitSave, bool InSaveFolder, bool HasSlotDigit, long Size, DateTime ModifiedUtc)>();
        for (int i = 0; i < candidates.Count; i++)
        {
            string p = candidates[i];
            try
            {
                if (!File.Exists(p)) continue;
                var info = new FileInfo(p);
                string ext = Path.GetExtension(p);
                string stem = Path.GetFileNameWithoutExtension(p);
                string parent = Path.GetFileName(Path.GetDirectoryName(p)) ?? "";
                bool isCfg = ConfigLikeExtensions.Contains(ext);
                bool isSettings = IsSettingsLikeFileName(p)
                    || p.Contains("_Data\\", StringComparison.OrdinalIgnoreCase)
                    || p.Contains("_Data/", StringComparison.OrdinalIgnoreCase);
                bool isExplicit = ExplicitSaveExtensions.Contains(ext);
                bool inSaveFolder = SaveFolderNames.Contains(parent)
                    || parent.StartsWith("slot", StringComparison.OrdinalIgnoreCase);
                bool hasDigit = stem.Any(char.IsAsciiDigit);
                existing.Add((p, i, isCfg, isSettings, isExplicit, inSaveFolder, hasDigit, info.Length, info.LastWriteTimeUtc));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        if (existing.Count == 0) return [];

        return existing
            .OrderByDescending(x =>
                !x.IsConfigLike && !x.IsSettingsLike && (x.InSaveFolder || x.IsExplicitSave) && x.Size >= 512 ? (x.HasSlotDigit ? 5 : 4)
                : !x.IsConfigLike && !x.IsSettingsLike && (x.IsExplicitSave || x.Size >= 256) ? 3
                : !x.IsConfigLike && !x.IsSettingsLike ? 2
                : !x.IsConfigLike ? 1
                : 0)
            .ThenByDescending(x => x.ModifiedUtc)
            .ThenBy(x => x.Order)
            .Select(x => x.Path)
            .ToArray();
    }

    /// <summary>
    /// Selects the primary save file from <paramref name="candidates"/>, strongly preferring real game save files
    /// (>= 256 B and non-config extensions like .sav/.save/.json/.dat/.gvas/.rpgsave) over small launcher/settings
    /// files (.cfg/.ini) that games rewrite on startup. Strictly read-only.
    /// </summary>
    public static string? SelectPrimarySaveCandidate(IReadOnlyList<string> candidates) =>
        RankSaveCandidates(candidates).FirstOrDefault();

    internal static bool IsLikelyModulePointer(IMemorySource memory, long value)
    {
        if (value <= 0) return false;
        ulong u = (ulong)value;
        foreach (var mod in memory.Modules)
        {
            if (mod.Length <= 0) continue;
            ulong end = mod.Address + (ulong)mod.Length;
            if (u >= mod.Address && u < end) return true;
        }
        return false;
    }

    static bool IsPrintableAsciiFourCC(long value)
    {
        if (value <= 0 || value > uint.MaxValue) return false;
        uint u = (uint)value;
        byte b0 = (byte)(u & 0xFF);
        byte b1 = (byte)((u >> 8) & 0xFF);
        byte b2 = (byte)((u >> 16) & 0xFF);
        byte b3 = (byte)((u >> 24) & 0xFF);
        return b0 is >= 0x20 and <= 0x7E
            && b1 is >= 0x20 and <= 0x7E
            && b2 is >= 0x20 and <= 0x7E
            && b3 is >= 0x20 and <= 0x7E;
    }

    static bool IsPlausibleCurrencyCandidate(IMemorySource memory, long v)
    {
        if (v is < 1000 or > 999_999_999) return false;
        if (v % 65536 == 0) return false;
        if (CommonResolutionOrNoiseScalars.Contains(v)) return false;
        if ((v & (v - 1)) == 0) return false; // pure power of 2
        if (IsPrintableAsciiFourCC(v)) return false; // reject 4-char ASCII strings like "E806" (909139013)
        if (IsLikelyModulePointer(memory, v)) return false;
        return true;
    }

    static void ExtractAsciiDecimalNumbers(ReadOnlySpan<byte> payload, HashSet<long> output)
    {
        int i = 0;
        while (i < payload.Length)
        {
            if (payload[i] is >= (byte)'0' and <= (byte)'9')
            {
                int start = i;
                long val = 0;
                int digits = 0;
                while (i < payload.Length && payload[i] is >= (byte)'0' and <= (byte)'9')
                {
                    if (digits < 10) val = val * 10 + (payload[i] - '0');
                    digits++;
                    i++;
                }
                if (digits is >= 4 and <= 9 && val is >= 1000 and <= 999_999_999)
                {
                    // Avoid matching inside hex/date strings like "2026" if flanked by '-', ':', '/' or alpha
                    bool leftSep = start == 0 || payload[start - 1] is (byte)' ' or (byte)'\t' or (byte)'\0' or (byte)':' or (byte)'=' or (byte)',' or (byte)'\r' or (byte)'\n';
                    bool rightSep = i >= payload.Length || payload[i] is (byte)' ' or (byte)'\t' or (byte)'\0' or (byte)',' or (byte)'\r' or (byte)'\n' or (byte)'G' or (byte)'g';
                    if (leftSep && rightSep) output.Add(val);
                }
            }
            else i++;
        }
    }

    /// <summary>
    /// Automatically inspects the most recent real save file for <paramref name="executablePath"/> during scan time
    /// (strictly read-only, bounded) and cross-matches structured fields, compact binary global streams (<= 2048 B),
    /// and cross-stream ASCII summary numbers (e.g. displayed party gold). Performs ZERO disk or memory writes.
    /// </summary>
    public static (IReadOnlyList<SaveCorroboratedLiveScalar> Globals, IReadOnlyList<BlueprintRecordFingerprint> SaveFingerprints)
        CorroborateLatestSaveWithMemory(
            IMemorySource memory,
            string? executablePath,
            IReadOnlyList<MemoryRegion>? scope = null,
            CancellationToken cancellation = default)
    {
        var (globals, fps, _) = CorroborateLatestSaveDetailed(memory, executablePath, scope, cancellation);
        return (globals, fps);
    }

    sealed record SaveCandidateInfo(
        string SavePath,
        List<(int Value, string Tag, int Offset, bool IsStructured, bool TextCorroborated, string StructuredLeaf)> StrictCandidates,
        List<(int Value, string Tag, int Offset)> FallbackCandidates,
        List<BlueprintRecordFingerprint> Fingerprints,
        List<byte[]> LargeStreams);

    /// <summary>
    /// Single-pass read-only scan across readable heap + main-executable writable sections (.data/.bss)
    /// for multiple Int32 target values simultaneously. Runs in ~200ms instead of N separate full-heap scans.
    /// Returns a map from target value to its list of live addresses (only for values with 1..maxHitsPerValue hits).
    /// </summary>
    static Dictionary<int, List<ulong>> ScanMultipleUniqueInt32s(
        IMemorySource memory,
        HashSet<int> targets,
        int maxHitsPerValue,
        IReadOnlyList<MemoryRegion>? scope,
        CancellationToken cancellation)
    {
        var result = new Dictionary<int, List<ulong>>();
        if (targets.Count == 0 || !memory.IsAlive) return result;

        var overflowed = new HashSet<int>();
        var regions = CollectReadableRegions(memory, scope);
        byte[] buf = new byte[ChunkBytes];
        ulong scanned = 0;

        foreach (var region in regions)
        {
            if (scanned >= MaxScanBytes || overflowed.Count >= targets.Count) break;
            ulong pos = region.Address;
            ulong regionEnd = region.Address + (ulong)Math.Max(0, region.Length);
            while (pos < regionEnd && scanned < MaxScanBytes && overflowed.Count < targets.Count)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min((ulong)ChunkBytes, regionEnd - pos);
                if (toRead < 4) break;
                if (!memory.Read(pos, buf, toRead)) { pos += (ulong)toRead; continue; }
                scanned += (ulong)toRead;

                int start = (int)((4 - (int)(pos % 4UL)) % 4);
                int limit = toRead - 4;
                var span = buf.AsSpan(0, toRead);
                for (int off = start; off <= limit; off += 4)
                {
                    int v = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(off, 4));
                    if (!targets.Contains(v) || overflowed.Contains(v)) continue;
                    ulong addr = pos + (ulong)off;
                    if (!result.TryGetValue(v, out var list))
                    {
                        list = new List<ulong>(4);
                        result[v] = list;
                    }
                    if (!list.Contains(addr))
                    {
                        list.Add(addr);
                        if (list.Count > maxHitsPerValue)
                        {
                            overflowed.Add(v);
                            result.Remove(v);
                        }
                    }
                }
                pos += (ulong)toRead;
            }
        }
        return result;
    }

    static SaveCandidateInfo? InspectSingleSaveFileForCorroboration(
        IMemorySource memory,
        string savePath,
        CancellationToken cancellation)
    {
        try
        {
            var strict = new List<(int Value, string Tag, int Offset, bool IsStructured, bool TextCorroborated, string StructuredLeaf)>();
            var fallback = new List<(int Value, string Tag, int Offset)>();
            var fingerprints = new List<BlueprintRecordFingerprint>();
            var largeStreams = new List<byte[]>();
            var seenStrict = new HashSet<int>();
            var seenFallback = new HashSet<int>();

            // 1. Try structured text/schema save format first (JSON / INI / XML / KV / RPG Maker / GVAS);
            //    repackable binary containers (BinaryInspection != null) go to step 2 for cross-stream currency & CHAR streams!
            try
            {
                var doc = SaveFormatDetector.Open(savePath);
                if (doc.Fields.Count > 0 && doc.Format != SaveFormat.Unknown && doc.BinaryInspection == null)
                {
                    var intMap = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
                    foreach (var f in doc.Fields)
                    {
                        if (!long.TryParse(f.RawValue, System.Globalization.NumberStyles.Integer,
                            System.Globalization.CultureInfo.InvariantCulture, out long v))
                            continue;
                        string leaf = f.Path.Split('.', '/', '[', ']').LastOrDefault(s => s.Length > 0) ?? f.Path;
                        if (!intMap.ContainsKey(leaf)) intMap[leaf] = v;

                        string low = leaf.ToLowerInvariant();
                        bool isCurrency = low.Contains("gold", StringComparison.Ordinal)
                            || low.Contains("money", StringComparison.Ordinal)
                            || low.Contains("coin", StringComparison.Ordinal)
                            || low.Contains("cash", StringComparison.Ordinal)
                            || low.Contains("credit", StringComparison.Ordinal);
                        if (isCurrency && v is >= 100 and <= 999_999_999 && !IsLikelyModulePointer(memory, v) && seenStrict.Add((int)v))
                            strict.Add(((int)v, leaf, 0, true, true, leaf));
                    }
                    if (intMap.Count >= 2)
                        fingerprints.Add(new BlueprintRecordFingerprint(0, $"存档({Path.GetFileName(savePath)})", intMap));
                    if (strict.Count > 0 || fingerprints.Count > 0)
                        return new SaveCandidateInfo(savePath, strict, fallback, fingerprints, largeStreams);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }

            // 2. Binary / compressed container save: check size BEFORE reading to prevent huge allocations
            var fileInfo = new FileInfo(savePath);
            if (!fileInfo.Exists || fileInfo.Length == 0 || fileInfo.Length > 8 * 1024 * 1024) return null;
            byte[] rawBytes = File.ReadAllBytes(savePath);
            if (rawBytes.Length == 0 || rawBytes.Length > 8 * 1024 * 1024) return null;
            var inspection = BinarySaveStreamInspector.Read(rawBytes).BinaryInspection;
            if (inspection is null) return null;

            var textSummaryNumbers = new HashSet<long>();
            foreach (var stream in inspection.Streams)
            {
                cancellation.ThrowIfCancellationRequested();
                if (stream.Payload.Length >= 4 && stream.ExpandedBytes <= 2048)
                    ExtractAsciiDecimalNumbers(stream.Payload, textSummaryNumbers);
                else if (stream.Payload.Length is >= 2048 and <= 512 * 1024 && largeStreams.Count < 4)
                    largeStreams.Add(stream.Payload);
            }

            foreach (var stream in inspection.Streams)
            {
                cancellation.ThrowIfCancellationRequested();
                if (stream.ExpandedBytes is < 4 or > 2048 || stream.Payload.Length < 4) continue;
                for (int off = 0; off <= stream.Payload.Length - 4; off += 4)
                {
                    int v = BinaryPrimitives.ReadInt32LittleEndian(stream.Payload.AsSpan(off, 4));
                    if (!IsPlausibleCurrencyCandidate(memory, v)) continue;
                    bool textMatch = textSummaryNumbers.Contains(v);
                    if (textMatch)
                    {
                        if (seenStrict.Add(v))
                            strict.Add((v, stream.Tag, off, false, true, ""));
                    }
                    else if (seenFallback.Add(v))
                    {
                        fallback.Add((v, stream.Tag, off));
                    }
                }
            }

            // Keep top 10 largest fallback scalars per save to keep candidate set crisp
            if (fallback.Count > 10)
            {
                fallback.Sort((a, b) => b.Value.CompareTo(a.Value));
                fallback.RemoveRange(10, fallback.Count - 10);
            }

            return new SaveCandidateInfo(savePath, strict, fallback, fingerprints, largeStreams);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// Detailed version of <see cref="CorroborateLatestSaveWithMemory"/> that also returns bounded decompressed
    /// entity/character streams (>= 2048 B, <= 512 KiB) so <see cref="BindByStructuralPlausibility"/> can boost
    /// active player heroes from the save file above static enemy templates. Zero disk or memory writes.
    /// Uses single-pass multi-value scanning across main-executable .data/.bss + heap (~200ms total).
    /// </summary>
    public static (IReadOnlyList<SaveCorroboratedLiveScalar> Globals, IReadOnlyList<BlueprintRecordFingerprint> SaveFingerprints, IReadOnlyList<byte[]> LargeStreams)
        CorroborateLatestSaveDetailed(
            IMemorySource memory,
            string? executablePath,
            IReadOnlyList<MemoryRegion>? scope = null,
            CancellationToken cancellation = default)
    {
        var (globals, fps, streams, _) = CorroborateLatestSaveWithActivePath(memory, executablePath, scope, cancellation);
        return (globals, fps, streams);
    }

    /// <summary>
    /// Extended version of <see cref="CorroborateLatestSaveDetailed"/> that also returns <c>MatchedSavePath</c>,
    /// the exact on-disk save file whose currency/state matched live process memory (so the Save Editor can
    /// automatically open the active loaded save slot rather than a different stale slot). Zero writes.
    /// </summary>
    public static (IReadOnlyList<SaveCorroboratedLiveScalar> Globals, IReadOnlyList<BlueprintRecordFingerprint> SaveFingerprints, IReadOnlyList<byte[]> LargeStreams, string? MatchedSavePath)
        CorroborateLatestSaveWithActivePath(
            IMemorySource memory,
            string? executablePath,
            IReadOnlyList<MemoryRegion>? scope = null,
            CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || string.IsNullOrWhiteSpace(executablePath))
            return ([], [], [], null);

        try
        {
            var candidates = SaveFileLocator.FindForExecutable(executablePath, cancellationToken: cancellation);
            var rankedPaths = RankSaveCandidates(candidates).Take(8).ToArray();
            if (rankedPaths.Length == 0) return ([], [], [], null);

            var saveInfos = new List<SaveCandidateInfo>(rankedPaths.Length);
            var fallbackFingerprints = new List<BlueprintRecordFingerprint>();
            var fallbackLargeStreams = new List<byte[]>();

            foreach (string savePath in rankedPaths)
            {
                cancellation.ThrowIfCancellationRequested();
                var info = InspectSingleSaveFileForCorroboration(memory, savePath, cancellation);
                if (info is null) continue;
                saveInfos.Add(info);
                if (fallbackFingerprints.Count == 0 && info.Fingerprints.Count > 0)
                    fallbackFingerprints.AddRange(info.Fingerprints);
                if (fallbackLargeStreams.Count == 0 && info.LargeStreams.Count > 0)
                    fallbackLargeStreams.AddRange(info.LargeStreams);
            }
            if (saveInfos.Count == 0) return ([], [], [], null);

            // Pass 1 (Single-pass memory scan across ALL strict structured/cross-stream currency values from top 8 saves):
            // Includes main-executable writable .data/.bss sections so static globals like party gold are found immediately!
            var strictTargets = new HashSet<int>();
            foreach (var info in saveInfos)
                foreach (var c in info.StrictCandidates)
                    strictTargets.Add(c.Value);

            if (strictTargets.Count > 0)
            {
                var strictHits = ScanMultipleUniqueInt32s(memory, strictTargets, maxHitsPerValue: 3, scope, cancellation);
                foreach (var info in saveInfos)
                {
                    var globals = new List<SaveCorroboratedLiveScalar>();
                    var seenAddrs = new HashSet<ulong>();
                    foreach (var c in info.StrictCandidates.OrderByDescending(x => x.Value))
                    {
                        if (!strictHits.TryGetValue(c.Value, out var addrs) || addrs.Count == 0) continue;
                        ulong chosen = addrs[0];
                        if (!seenAddrs.Add(chosen)) continue;
                        string valStr = c.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string label = c.IsStructured
                            ? $"金钱/资金 (gold · {c.StructuredLeaf})"
                            : $"金钱/全局资源 (gold · {c.Tag}+0x{c.Offset:X} · 存档双向印证)";
                        string evidence = c.IsStructured
                            ? $"由存档 {Path.GetFileName(info.SavePath)} 自动跨查内存命中（全内存 {addrs.Count} 处，只读）"
                            : $"存档 {Path.GetFileName(info.SavePath)} [{c.Tag}] 二进制值与存档摘要文本双向一致，并命中活体内存（{addrs.Count} 处，只读）";
                        globals.Add(new SaveCorroboratedLiveScalar(label, chosen, NumberKind.Int32, valStr, evidence));
                        if (!c.IsStructured || globals.Count >= 4) break;
                    }
                    if (globals.Count > 0)
                    {
                        return (globals,
                            info.Fingerprints.Count > 0 ? info.Fingerprints : fallbackFingerprints,
                            info.LargeStreams.Count > 0 ? info.LargeStreams : fallbackLargeStreams,
                            info.SavePath);
                    }
                }
            }

            // Pass 2 (Single-pass fallback only if Pass 1 matched 0 saves): check top 3 saves' non-ASCII high-value scalars.
            var fallbackTargets = new HashSet<int>();
            foreach (var info in saveInfos.Take(3))
                foreach (var c in info.FallbackCandidates)
                    fallbackTargets.Add(c.Value);

            if (fallbackTargets.Count > 0)
            {
                var fbHits = ScanMultipleUniqueInt32s(memory, fallbackTargets, maxHitsPerValue: 3, scope, cancellation);
                foreach (var info in saveInfos.Take(3))
                {
                    var globals = new List<SaveCorroboratedLiveScalar>();
                    var seenAddrs = new HashSet<ulong>();
                    foreach (var c in info.FallbackCandidates.OrderByDescending(x => x.Value))
                    {
                        if (!fbHits.TryGetValue(c.Value, out var addrs) || addrs.Count == 0) continue;
                        ulong chosen = addrs[0];
                        if (!seenAddrs.Add(chosen)) continue;
                        string valStr = c.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        string label = $"存档全局数值 ({c.Tag}+0x{c.Offset:X} · 疑似金钱/资源)";
                        string evidence = $"存档 {Path.GetFileName(info.SavePath)} [{c.Tag}] 唯一大额值自动印证活体内存（命中 {addrs.Count} 处，只读）";
                        globals.Add(new SaveCorroboratedLiveScalar(label, chosen, NumberKind.Int32, valStr, evidence));
                        if (globals.Count >= 3) break;
                    }
                    if (globals.Count > 0)
                    {
                        return (globals,
                            info.Fingerprints.Count > 0 ? info.Fingerprints : fallbackFingerprints,
                            info.LargeStreams.Count > 0 ? info.LargeStreams : fallbackLargeStreams,
                            info.SavePath);
                    }
                }
            }

            return ([], fallbackFingerprints, fallbackLargeStreams, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return ([], [], [], null);
        }
    }

    /// <summary>
    /// Discovers plaintext game data tables in the installation directory of <paramref name="executablePath"/>
    /// and converts top structured records into read-only <see cref="BlueprintRecordFingerprint"/> hints for
    /// zero-change live struct binding. Strictly read-only and bounded; returns empty on any I/O failure.
    /// </summary>
    public static IReadOnlyList<BlueprintRecordFingerprint> LoadFingerprintsFromInstallDir(
        string? executablePath,
        CancellationToken cancellation = default,
        int maxTables = 4,
        int maxRecordsPerTable = 48)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return [];
        string? installDir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir)) return [];

        try
        {
            var discovered = GameDataTableDiscovery.Discover(installDir, cancellation, TimeSpan.FromMilliseconds(400));
            if (discovered.Candidates.Count == 0) return [];

            var list = new List<BlueprintRecordFingerprint>();
            foreach (var cand in discovered.Candidates.Take(Math.Max(1, maxTables)))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var doc = GameDataTableParser.Open(cand.FilePath);
                    var index = new GameDataTableIndex(doc);
                    int taken = 0;
                    foreach (var rec in index.Records)
                    {
                        if (rec.IntegerFields.Count < 2) continue;
                        list.Add(new BlueprintRecordFingerprint(rec.RecordIndex, rec.DisplayKey, rec.IntegerFields));
                        if (++taken >= maxRecordsPerTable) break;
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
            }
            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
        {
            return [];
        }
    }

    /// <summary>
    /// Builds a read-only item/equipment ID -> DisplayName lookup dictionary from discovered item/equipment
    /// data tables in the installation directory of <paramref name="executablePath"/> (combining explicit id/index
    /// columns and 1-based sequential record indices for tables without explicit id fields). Zero disk writes.
    /// </summary>
    public static IReadOnlyDictionary<int, string> LoadItemIdNameLookup(
        string? executablePath,
        CancellationToken cancellation = default,
        int maxTables = 4)
    {
        var map = new Dictionary<int, string>();
        if (string.IsNullOrWhiteSpace(executablePath)) return map;
        string? installDir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir)) return map;

        try
        {
            var discovered = GameDataTableDiscovery.Discover(installDir, cancellation, TimeSpan.FromMilliseconds(400));
            if (discovered.Candidates.Count == 0) return map;

            // Prefer tables whose field names or file names look like item/equipment definitions
            foreach (var cand in discovered.Candidates.Take(Math.Max(1, maxTables)))
            {
                cancellation.ThrowIfCancellationRequested();
                try
                {
                    var doc = GameDataTableParser.Open(cand.FilePath);
                    var index = new GameDataTableIndex(doc);
                    string fileName = Path.GetFileName(cand.FilePath);
                    bool looksLikeItems = fileName.Contains("item", StringComparison.OrdinalIgnoreCase)
                        || fileName.Contains("equip", StringComparison.OrdinalIgnoreCase)
                        || fileName.Contains("weapon", StringComparison.OrdinalIgnoreCase)
                        || index.FieldSummaries.Any(s =>
                            s.FieldName.Contains("equip", StringComparison.OrdinalIgnoreCase)
                            || s.FieldName.Contains("use_level", StringComparison.OrdinalIgnoreCase)
                            || s.FieldName.Contains("add_attack", StringComparison.OrdinalIgnoreCase)
                            || s.FieldName.Contains("price", StringComparison.OrdinalIgnoreCase));
                    if (!looksLikeItems) continue;

                    var source = index.IdNameDictionary.Count > 0 ? index.IdNameDictionary : index.SequentialNameDictionary;
                    foreach (var kv in source)
                        map.TryAdd(kv.Key, kv.Value);
                    if (map.Count > 0) break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        return map;
    }

    /// <summary>
    /// Extracts all positive item/equipment IDs currently worn in equipment slots across the given character instances.
    /// </summary>
    public static HashSet<int> ExtractEquippedItemIds(IEnumerable<BoundBlueprintInstance> instances)
    {
        var ids = new HashSet<int>();
        foreach (var inst in instances)
        {
            foreach (var f in inst.Fields)
            {
                if (f.IsLikelyInternalNoise) continue;
                string low = f.FieldName.ToLowerInvariant();
                bool isEquip = f.Category.Equals("equipment", StringComparison.OrdinalIgnoreCase)
                    || low.StartsWith("equip_", StringComparison.Ordinal)
                    || low is "weapon" or "armor" or "helmet" or "shield" or "accessory" or "carry_item";
                if (isEquip && int.TryParse(f.CurrentValue, System.Globalization.NumberStyles.Integer,
                    System.Globalization.CultureInfo.InvariantCulture, out int id) && id is > 0 and <= 100_000)
                {
                    ids.Add(id);
                }
            }
        }
        return ids;
    }

    /// <summary>
    /// Classifies whether a recovered blueprint represents a character/player/unit entity (having core survival/growth/
    /// attribute stats like hp, mp, level, exp, str/con/dex/attack/defense/move) versus an item/skill template table.
    /// </summary>
    public static bool IsCharacterEntityBlueprint(NativeStructBlueprint bp)
    {
        int coreHits = 0;
        bool hasHpOrLevel = false;
        foreach (var f in bp.Fields)
        {
            if (f.IsObjectPointer || f.IsLikelyInternalNoise || (!IsIntegerKind(f.Kind) && f.Kind != NumberKind.Float32)) continue;
            string low = f.FieldName.ToLowerInvariant();
            if (low is "hp" or "max_hp" or "health" or "max_health" or "level" or "lv" or "lvl")
                hasHpOrLevel = true;
            if (TryGetEntityFieldDomain(low, out _, out _, out _))
                coreHits++;
        }
        return hasHpOrLevel && coreHits >= 4;
    }

    static bool TryGetEntityFieldDomain(string lowerName, out long min, out long max, out bool mustBePositive)
    {
        mustBePositive = false;
        min = 0; max = 0;
        if (lowerName is "level" or "lv" or "lvl") { min = 1; max = 500; mustBePositive = true; return true; }
        if (lowerName is "hp" or "max_hp" or "health" or "max_health" or "life" or "cur_hp") { min = 1; max = 999_999; mustBePositive = true; return true; }
        if (lowerName is "mp" or "max_mp" or "mana" or "max_mana" or "sp" or "stamina" or "energy") { min = 0; max = 999_999; return true; }
        if (lowerName is "move_point" or "move" or "mov" or "ap" or "action_point") { min = 1; max = 99; mustBePositive = true; return true; }
        if (lowerName is "exp" or "xp" or "gold" or "money" or "coin" or "coins") { min = 0; max = 999_999_999; return true; }
        if (lowerName is "job" or "real_job" or "class" or "class_id" or "race" or "country") { min = 0; max = 100_000; return true; }
        if (lowerName is "armorvalue" or "armortype" or "shield" or "frags" or "kills" or "score") { min = 0; max = 99_999; return true; }
        if (lowerName is "gravity" or "takedamage") { min = 0; max = 16; return true; }
        if (lowerName is "maxspeed") { min = 0; max = 5_000; return true; }
        if (lowerName is "weapons") { min = int.MinValue; max = int.MaxValue; return true; }
        if (lowerName is "attr_str" or "attr_dex" or "attr_con" or "attr_mind" or "attr_int" or "attr_vit" or "attr_agi" or "attr_luk"
            or "str" or "dex" or "con" or "vit" or "agi" or "luk" or "mind" or "strength" or "agility" or "intelligence"
            or "attack_power" or "defense" or "magic_power" or "atk" or "def" or "speed" or "spd" or "power" or "armor")
        {
            min = 1; max = 9_999; mustBePositive = true; return true;
        }
        return false;
    }

    static bool TryReadPlausibleScalar(ReadOnlySpan<byte> bytes, NumberKind kind, out double value)
    {
        if (kind == NumberKind.Float32)
        {
            float f = BinaryPrimitives.ReadSingleLittleEndian(bytes);
            if (!float.IsFinite(f) || (f != 0f && Math.Abs(f) < 1e-4f))
            {
                value = 0;
                return false;
            }
            value = f;
            return true;
        }
        value = ReadInteger(bytes, kind);
        return true;
    }

    /// <summary>
    /// Zero-input, zero-data-table structural plausibility scanner for recovered Character/Player/Unit blueprints.
    /// Locates live entity structs (and contiguous party/unit arrays) by verifying exact compiler-recovered field
    /// offsets against universal RPG/SLG/Action stat domains, value diversity, repeating array stride, and active-player
    /// richness (preferring equipped / leveled / save-corroborated heroes over Level-1 enemy templates).
    /// Strictly read-only (zero memory writes).
    /// </summary>
    public static IReadOnlyList<BoundBlueprintInstance> BindByStructuralPlausibility(
        IMemorySource memory,
        IReadOnlyList<NativeStructBlueprint> blueprints,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default,
        IReadOnlyList<byte[]>? saveLargeStreams = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || blueprints.Count == 0) return [];

        var charBlueprints = blueprints.Where(IsCharacterEntityBlueprint).Take(3).ToArray();
        if (charBlueprints.Length == 0) return [];

        var regions = CollectReadableRegions(memory, scope);
        if (regions.Count == 0) return [];

        var results = new List<BoundBlueprintInstance>();
        foreach (var bp in charBlueprints)
        {
            cancellation.ThrowIfCancellationRequested();
            var domainFields = new List<(NativeBlueprintField Field, long Min, long Max, bool MustPos)>();
            foreach (var f in bp.Fields)
            {
                if (f.IsObjectPointer || f.IsLikelyInternalNoise || (!IsIntegerKind(f.Kind) && f.Kind != NumberKind.Float32)) continue;
                if (TryGetEntityFieldDomain(f.FieldName.ToLowerInvariant(), out long mn, out long mx, out bool pos))
                    domainFields.Add((f, mn, mx, pos));
            }
            if (domainFields.Count < 4) continue;

            // Choose the tightest positive anchor field (prefer level [1..500] or move_point [1..99], else health/hp [1..999999])
            var anchor = domainFields.FirstOrDefault(x => x.Field.FieldName.Equals("level", StringComparison.OrdinalIgnoreCase))
                is { Field: not null } lv ? lv
                : domainFields.FirstOrDefault(x => x.MustPos && x.Max <= 500) is { Field: not null } tight ? tight
                : domainFields.FirstOrDefault(x => x.MustPos);
            if (anchor.Field == null) continue;
            bool hasFloatDomain = domainFields.Any(x => x.Field.Kind == NumberKind.Float32);

            int minOff = domainFields.Min(x => x.Field.OffsetBytes);
            int maxEnd = domainFields.Max(x => x.Field.OffsetBytes + Numbers.Size(x.Field.Kind));
            if (maxEnd - minOff <= 0 || maxEnd - minOff > 0x4000) continue;

            int anchorSz = Numbers.Size(anchor.Field.Kind);
            int align = anchorSz >= 4 ? 4 : anchorSz;
            byte[] buf = new byte[ChunkBytes];
            byte[] verifyBuf = new byte[maxEnd - minOff];
            ulong scanned = 0;

            var plausibleBases = new List<(ulong BaseAddr, int Score, int DistinctNonZero)>();
            var seen = new HashSet<ulong>();

            foreach (var region in regions)
            {
                if (scanned >= MaxScanBytes || plausibleBases.Count >= 131072) break;
                int regionHits = 0;
                ulong pos = region.Address;
                ulong regionEnd = region.Address + (ulong)Math.Max(0, region.Length);
                while (pos < regionEnd && scanned < MaxScanBytes && plausibleBases.Count < 131072 && regionHits < 64)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min((ulong)ChunkBytes, regionEnd - pos);
                    if (toRead < anchorSz) break;
                    if (!memory.Read(pos, buf, toRead)) { pos += (ulong)toRead; continue; }
                    scanned += (ulong)toRead;

                    int limit = toRead - anchorSz;
                    int anchorRel = anchor.Field.OffsetBytes - minOff;
                    var chunkSpan = buf.AsSpan(0, toRead);
                    for (int i = 0; i <= limit; i += align)
                    {
                        if (!TryReadPlausibleScalar(chunkSpan.Slice(i, anchorSz), anchor.Field.Kind, out double av)) continue;
                        if (av < anchor.Min || av > anchor.Max) continue;

                        ulong hitAddr = pos + (ulong)i;
                        if (hitAddr < (ulong)anchor.Field.OffsetBytes) continue;
                        ulong baseAddr = hitAddr - (ulong)anchor.Field.OffsetBytes;
                        if (seen.Contains(baseAddr)) continue;

                        ReadOnlySpan<byte> vSpan;
                        int vStart = i - anchorRel;
                        if (vStart >= 0 && vStart + verifyBuf.Length <= toRead)
                        {
                            vSpan = chunkSpan.Slice(vStart, verifyBuf.Length);
                        }
                        else
                        {
                            if (!memory.Read(baseAddr + (ulong)minOff, verifyBuf, verifyBuf.Length)) continue;
                            vSpan = verifyBuf;
                        }

                        int passed = 0;
                        int posPassed = 0;
                        int totalPos = 0;
                        var nonZeroVals = new HashSet<long>();
                        var seqVals = new List<long>();
                        bool hardFail = false;
                        double? seenHealth = null, seenMaxHealth = null;

                        foreach (var df in domainFields)
                        {
                            int rel = df.Field.OffsetBytes - minOff;
                            int fsz = Numbers.Size(df.Field.Kind);
                            if (!TryReadPlausibleScalar(vSpan.Slice(rel, fsz), df.Field.Kind, out double v))
                            {
                                hardFail = true; break;
                            }
                            if (df.MustPos) totalPos++;
                            string lowFn = df.Field.FieldName.ToLowerInvariant();
                            if (v < df.Min || v > df.Max)
                            {
                                // Reject pointer-like garbage, negative corruption, out-of-range small enum/flag floats,
                                // and zero/fractional vital health fields (e.g. max_health=0 or 0.0428 on texture/UV/matrix buffers!)
                                bool isVitalHealth = lowFn is "health" or "hp" or "max_health" or "max_hp";
                                if ((v < 0 && df.Min >= 0)
                                    || (hasFloatDomain && isVitalHealth && v < df.Min)
                                    || (df.Max <= 16 && v > df.Max)
                                    || (v >= 0x00400000L && df.Max < 0x00400000L))
                                {
                                    hardFail = true; break;
                                }
                                continue;
                            }
                            if (hasFloatDomain && df.Field.Kind == NumberKind.Float32)
                            {
                                // Reject tiny UV/normalized floats (e.g. armorvalue = 0.00104167 = 1/960) and fractional enum flags
                                if ((lowFn is "health" or "hp" or "max_health" or "max_hp" or "armorvalue" or "frags")
                                    && v > 0 && v < 0.5)
                                {
                                    hardFail = true; break;
                                }
                                if ((lowFn is "takedamage") && Math.Abs(v - Math.Round(v)) > 0.01)
                                {
                                    hardFail = true; break;
                                }
                                if (lowFn == "gravity" && v > 0 && v < 0.2)
                                {
                                    hardFail = true; break;
                                }
                            }
                            if (lowFn is "health" or "hp") seenHealth = v;
                            else if (lowFn is "max_health" or "max_hp") seenMaxHealth = v;
                            passed++;
                            if (df.MustPos && v > 0) posPassed++;
                            long quant = (long)Math.Round(v);
                            if (v > 0) nonZeroVals.Add(quant);
                            seqVals.Add(quant);
                        }

                        if (!hardFail && seenHealth.HasValue && seenMaxHealth.HasValue)
                        {
                            // Reject impossible health/max_health pairs (e.g. hp=800 vs max_hp=120, or fractional float garbage 228613.031)
                            if (seenMaxHealth.Value < 10
                                || seenHealth.Value > seenMaxHealth.Value * 2.0 + 1.0
                                || (seenMaxHealth.Value > 50_000 && seenHealth.Value < 50))
                            {
                                hardFail = true;
                            }
                            else if (hasFloatDomain && Math.Abs(seenMaxHealth.Value - Math.Round(seenMaxHealth.Value)) > 0.01)
                            {
                                hardFail = true;
                            }
                        }

                        // Strict multi-field plausibility: almost all domain fields valid, sufficient non-zero diversity, not linear progression
                        int minRequired = hasFloatDomain ? Math.Max(4, domainFields.Count - 1) : Math.Max(4, domainFields.Count - 2);
                        int minDistinct = hasFloatDomain ? 2 : 4;
                        if (!hardFail && passed >= minRequired && posPassed >= Math.Max(hasFloatDomain ? 2 : 3, totalPos - 2)
                            && nonZeroVals.Count >= minDistinct && !IsTrivialLinearRun(seqVals))
                        {
                            seen.Add(baseAddr);
                            plausibleBases.Add((baseAddr, passed * 10 + nonZeroVals.Count, nonZeroVals.Count));
                            regionHits++;
                            if (plausibleBases.Count >= 131072 || regionHits >= 64) break;
                        }
                    }
                    pos += (ulong)toRead;
                }
            }

            if (plausibleBases.Count == 0) continue;

            // Corroborate repeating struct array strides across ALL distinct candidate chains (not just the longest
            // static template table!), then rank chains by save-stream corroboration FIRST so the active live party
            // array always beats a larger static enemy/monster definition table!
            plausibleBases.Sort((a, b) => a.BaseAddr.CompareTo(b.BaseAddr));
            var candidateChains = new List<(int Stride, List<ulong> Chain)>();
            var usedInChain = new HashSet<ulong>();

            for (int i = 0; i < plausibleBases.Count && candidateChains.Count < 2048; i++)
            {
                ulong b0 = plausibleBases[i].BaseAddr;
                if (usedInChain.Contains(b0)) continue;
                int bestLocalStride = 0;
                List<ulong> bestLocalChain = [];
                int minAllowedStride = bp.BaseRegister == "table"
                    ? Math.Max(32, bp.EstimatedMinStride)
                    : Math.Max(32, bp.EstimatedMinStride / 2);
                int maxAllowedStride = Math.Min(0x4000, Math.Max(bp.EstimatedMinStride * 4, 0x1000));
                for (int j = i + 1; j < Math.Min(plausibleBases.Count, i + 16); j++)
                {
                    ulong diff = plausibleBases[j].BaseAddr - b0;
                    if (diff < (ulong)minAllowedStride || diff > (ulong)maxAllowedStride || (diff & 3) != 0)
                        continue;
                    int stride = (int)diff;
                    var chain = new List<ulong> { b0, plausibleBases[j].BaseAddr };
                    ulong cursor = plausibleBases[j].BaseAddr;
                    while (chain.Count < 256)
                    {
                        bool advanced = false;
                        for (int gap = 1; gap <= 4; gap++)
                        {
                            ulong candidate = cursor + (ulong)(stride * gap);
                            if (seen.Contains(candidate))
                            {
                                chain.Add(candidate);
                                cursor = candidate;
                                advanced = true;
                                break;
                            }
                        }
                        if (!advanced) break;
                    }
                    if (chain.Count > bestLocalChain.Count)
                    {
                        bestLocalChain = chain;
                        bestLocalStride = stride;
                    }
                }
                if (bestLocalChain.Count >= 2)
                {
                    foreach (ulong addr in bestLocalChain) usedInChain.Add(addr);
                    candidateChains.Add((bestLocalStride, bestLocalChain));
                }
            }

            if (candidateChains.Count > 0)
            {
                var evaluatedChains = new List<(int Stride, int TotalCount, int SaveMatches, int TopRichness, int CompositeScore,
                    List<(ulong BaseAddr, IReadOnlyList<BoundBlueprintField> Fields, int Richness, bool SaveMatched)> Units)>();
                foreach (var (st, chain) in candidateChains)
                {
                    var units = new List<(ulong BaseAddr, IReadOnlyList<BoundBlueprintField> Fields, int Richness, bool SaveMatched)>();
                    var distinctSigs = new HashSet<string>(StringComparer.Ordinal);
                    int saveMatches = 0;
                    foreach (ulong baseAddr in chain)
                    {
                        var boundFields = ReadBlueprintInstanceFields(memory, bp, baseAddr);
                        if (boundFields.Count < 4) continue;
                        string sig = string.Join("|", boundFields.Take(6).Select(f => f.CurrentValue));
                        bool isNewSig = distinctSigs.Add(sig);
                        bool saveMatched = MatchesAnySaveStreamSlice(memory, baseAddr, minOff, maxEnd, saveLargeStreams);
                        if (saveMatched && isNewSig) saveMatches++;
                        int richness = ScoreActiveEntityRichness(boundFields, saveMatched);
                        units.Add((baseAddr, boundFields, richness, saveMatched));
                    }
                    if (units.Count > 0)
                    {
                        int topRich = units.Max(u => u.Richness);
                        // Cross-game structural chain corroboration:
                        // 1) Save-stream match (dominates for RPG/SLG save-backed games)
                        // 2) Bidirectional C++ companion back-pointer proof ([ent+delta]->priv with [priv+back]==ent & shared module vptr)
                        // 3) Tight array stride (<= 2x struct size) & homogeneous unit count (prevents 2-unit float coincidences)
                        int companionProof = 0;
                        if (units.Count >= 2)
                        {
                            var probeInsts = units.Take(6).Select((u, idx) => new BoundBlueprintInstance(
                                bp.Id, bp.Label, $"#{idx + 1}", u.BaseAddr, st, u.Fields.Count, domainFields.Count, "", u.Fields)).ToList();
                            int ptrWidth = bp.PointerWidthBytes == 8 ? 8 : 4;
                            if (TryLocateCompanionLinks(memory, probeInsts, ptrWidth, out _, out var compLinks) && compLinks.Count >= 2)
                                companionProof = 500 + Math.Min(compLinks.Count, 6) * 25;
                        }
                        int tightStrideBonus = st <= Math.Max(bp.EstimatedMinStride * 2, 0x400) ? 80 : 0;
                        int lengthBonus = Math.Min(chain.Count, 12) * 30;
                        int composite = Math.Min(saveMatches, 4) * 200
                            + companionProof
                            + topRich
                            + tightStrideBonus
                            + lengthBonus
                            + Math.Min(distinctSigs.Count, 6) * 20;
                        evaluatedChains.Add((st, chain.Count, saveMatches, topRich, composite, units));
                    }
                }

                var chosenChain = evaluatedChains
                    .OrderByDescending(c => c.CompositeScore)
                    .ThenByDescending(c => c.SaveMatches)
                    .ThenByDescending(c => c.TopRichness)
                    .ThenByDescending(c => c.TotalCount)
                    .FirstOrDefault();

                if (chosenChain.Units is { Count: > 0 })
                {
                    // For Float32 FPS/action entity arrays with no save corroboration:
                    // 1) Step backward up to 4 strides to recover Slot 0 if the local player happened to be dead/0-HP at scan time
                    //    (verified strictly via bidirectional companion back-pointer into the same module!).
                    // 2) If companion C++ vtables distinguish a unique local-player class (count == 1) from shared AI/BOT subclasses
                    //    (count >= 2), pin that unique human player FIRST; otherwise preserve lowest address (Slot 0) first!
                    static bool HasValidMaxHealthCap(IReadOnlyList<BoundBlueprintField> fields)
                    {
                        var mhp = fields.FirstOrDefault(f => f.FieldName.Equals("max_health", StringComparison.OrdinalIgnoreCase)
                            || f.FieldName.Equals("max_hp", StringComparison.OrdinalIgnoreCase));
                        if (mhp is null) return true;
                        return double.TryParse(mhp.CurrentValue, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out double v)
                            && double.IsFinite(v) && v >= 10 && Math.Abs(v - Math.Round(v)) <= 0.01;
                    }

                    var chainUnits = chosenChain.Units.OrderBy(u => u.BaseAddr).ToList();
                    ulong? uniquePlayerBase = null;
                    if (hasFloatDomain && chosenChain.SaveMatches == 0)
                    {
                        int ptrWidth = bp.PointerWidthBytes == 8 ? 8 : 4;
                        ulong firstAddr = chainUnits[0].BaseAddr;
                        for (int back = 1; back <= 4; back++)
                        {
                            ulong step = (ulong)(chosenChain.Stride * back);
                            if (firstAddr <= step) break;
                            ulong prevAddr = firstAddr - step;
                            if (chainUnits.Any(u => u.BaseAddr == prevAddr)) continue;
                            var probePrev = ReadBlueprintInstanceFields(memory, bp, prevAddr);
                            if (probePrev.Count < 4 || !HasValidMaxHealthCap(probePrev)) break;
                            var testGroup = new List<BoundBlueprintInstance>
                            {
                                new(bp.Id, bp.Label, "#0", prevAddr, chosenChain.Stride, probePrev.Count, domainFields.Count, "", probePrev),
                                new(bp.Id, bp.Label, "#1", chainUnits[0].BaseAddr, chosenChain.Stride, chainUnits[0].Fields.Count, domainFields.Count, "", chainUnits[0].Fields)
                            };
                            if (TryLocateCompanionLinks(memory, testGroup, ptrWidth, out _, out var prevLinks)
                                && prevLinks.Any(l => l.Instance.BaseAddress == prevAddr))
                            {
                                chainUnits.Insert(0, (prevAddr, probePrev, ScoreActiveEntityRichness(probePrev, false), false));
                            }
                            else break;
                        }

                        var probeAll = chainUnits.Where(u => HasValidMaxHealthCap(u.Fields)).Take(12).Select((u, idx) => new BoundBlueprintInstance(
                            bp.Id, bp.Label, $"#{idx + 1}", u.BaseAddr, chosenChain.Stride, u.Fields.Count, domainFields.Count, "", u.Fields)).ToList();
                        if (TryLocateCompanionLinks(memory, probeAll, ptrWidth, out _, out var allLinks) && allLinks.Count >= 3)
                        {
                            var vtableGroups = allLinks.GroupBy(l => l.VftableAddress).ToList();
                            if (vtableGroups.Count >= 2)
                            {
                                var singleton = vtableGroups.Where(g => g.Count() == 1)
                                    .Select(g => g.First().Instance.BaseAddress)
                                    .OrderBy(a => a)
                                    .FirstOrDefault();
                                if (singleton != 0 && vtableGroups.Any(g => g.Count() >= 2))
                                    uniquePlayerBase = singleton;
                            }
                        }
                    }

                    var orderedUnits = hasFloatDomain && chosenChain.SaveMatches == 0
                        ? chainUnits
                            .OrderByDescending(u => uniquePlayerBase.HasValue && u.BaseAddr == uniquePlayerBase.Value ? 1 : 0)
                            .ThenBy(u => u.BaseAddr)
                            .Take(4)
                        : chosenChain.Units
                            .OrderByDescending(u => u.SaveMatched ? 1 : 0)
                            .ThenByDescending(u => u.Richness)
                            .ThenBy(u => u.BaseAddr)
                            .Take(4);
                    int unitNo = 0;
                    foreach (var unit in orderedUnits)
                    {
                        unitNo++;
                        string saveNote = unit.SaveMatched ? " · 与最新存档角色块精确一致" : "";
                        results.Add(new BoundBlueprintInstance(
                            bp.Id,
                            bp.Label,
                            $"角色 #{unitNo}",
                            unit.BaseAddr,
                            chosenChain.Stride,
                            unit.Fields.Count,
                            domainFields.Count,
                            $"零变化结构特征+阵列步长 0x{chosenChain.Stride:X} 命中（共 {chosenChain.TotalCount} 个同构单位{saveNote}）",
                            unit.Fields));
                    }
                }
            }
            else
            {
                // Single-entity fallback (only if very strong >= 7 domain fields with >= 5 distinct values)
                foreach (var hit in plausibleBases.OrderByDescending(x => x.Score).Take(2))
                {
                    if (hit.Score < 75 || hit.DistinctNonZero < 5) continue;
                    var boundFields = ReadBlueprintInstanceFields(memory, bp, hit.BaseAddr);
                    if (boundFields.Count < 6) continue;
                    results.Add(new BoundBlueprintInstance(
                        bp.Id,
                        bp.Label,
                        $"角色/核心实体 0x{hit.BaseAddr:X}",
                        hit.BaseAddr,
                        null,
                        boundFields.Count,
                        domainFields.Count,
                        $"零变化结构特征命中 {domainFields.Count} 项核心域校验",
                        boundFields));
                }
            }
        }

        return results;
    }

    static int ScoreActiveEntityRichness(IReadOnlyList<BoundBlueprintField> fields, bool saveMatched)
    {
        int score = saveMatched ? 500 : 0;
        int equipCount = 0;
        foreach (var f in fields)
        {
            if (f.IsLikelyInternalNoise) continue;
            if (!long.TryParse(f.CurrentValue, System.Globalization.NumberStyles.Integer,
                System.Globalization.CultureInfo.InvariantCulture, out long v))
                continue;
            string low = f.FieldName.ToLowerInvariant();
            if (low is "exp" or "xp" && v > 0) score += 60;
            else if (low is "level" or "lv" or "lvl" && v > 1) score += 30 + (int)Math.Min(v, 100);
            else if (low is "hp" or "max_hp" or "health" or "max_health")
            {
                if (v >= 500) score += 80;
                else if (v >= 100) score += 40;
                else if (v > 0) score += 10;
            }
            else if (low is "mp" or "max_mp" or "mana" && v >= 50) score += 25;
            else if ((low.StartsWith("equip_", StringComparison.Ordinal) || f.Category.Equals("equipment", StringComparison.OrdinalIgnoreCase))
                && v is > 0 and <= 100_000)
            {
                if (equipCount < 6) { score += 35; equipCount++; }
            }
            else if (low is "attr_str" or "attr_con" or "attr_dex" or "attr_mind" or "attack_power" or "defense" && v >= 50)
            {
                score += 15;
            }
        }
        return score;
    }

    static bool MatchesAnySaveStreamSlice(
        IMemorySource memory,
        ulong baseAddr,
        int minOff,
        int maxEnd,
        IReadOnlyList<byte[]>? saveLargeStreams)
    {
        if (saveLargeStreams is null || saveLargeStreams.Count == 0) return false;
        int span = maxEnd - minOff;
        if (span < 16 || span > 0x2000) return false;
        byte[] live = new byte[span];
        if (!memory.Read(baseAddr + (ulong)minOff, live, span)) return false;

        // Pick up to 4 non-overlapping informative 16-byte stat windows (at least 3 non-zero Int32s)
        // so live structs match the save stream even if one early block (like exp/hp) changed since saving!
        int testedSlices = 0;
        for (int off = 0; off <= span - 16 && testedSlices < 4; off += 4)
        {
            int a = BinaryPrimitives.ReadInt32LittleEndian(live.AsSpan(off, 4));
            int b = BinaryPrimitives.ReadInt32LittleEndian(live.AsSpan(off + 4, 4));
            int c = BinaryPrimitives.ReadInt32LittleEndian(live.AsSpan(off + 8, 4));
            int d = BinaryPrimitives.ReadInt32LittleEndian(live.AsSpan(off + 12, 4));
            int nonZero = (a != 0 ? 1 : 0) + (b != 0 ? 1 : 0) + (c != 0 ? 1 : 0) + (d != 0 ? 1 : 0);
            if (nonZero < 3) continue;
            if (a == b && b == c) continue;
            testedSlices++;
            ReadOnlySpan<byte> needle = live.AsSpan(off, 16);
            foreach (var stream in saveLargeStreams)
            {
                if (stream.AsSpan().IndexOf(needle) >= 0)
                    return true;
            }
            off += 12; // advance past this 16B slice (+4 from loop header = +16)
        }
        return false;
    }

    static bool IsTrivialLinearRun(List<long> vals)
    {
        if (vals.Count < 4) return false;
        long d = vals[1] - vals[0];
        for (int i = 2; i < vals.Count; i++)
            if (vals[i] - vals[i - 1] != d) return false;
        return true;
    }

    /// <summary>
    /// Locates live struct instances in <paramref name="memory"/> by matching <paramref name="blueprints"/>
    /// against known data-table <paramref name="records"/> (e.g. from Item/Char/Skill config tables).
    /// Requires at least 2 overlapping non-zero numeric fields per record; strictly read-only.
    /// </summary>
    public static IReadOnlyList<BoundBlueprintInstance> BindByRecordFingerprints(
        IMemorySource memory,
        IReadOnlyList<NativeStructBlueprint> blueprints,
        IReadOnlyList<BlueprintRecordFingerprint> records,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || blueprints.Count == 0 || records.Count == 0) return [];

        var regions = CollectReadableRegions(memory, scope);
        if (regions.Count == 0) return [];

        var results = new List<BoundBlueprintInstance>();
        var seenBases = new HashSet<(string, ulong)>();

        foreach (var bp in blueprints)
        {
            cancellation.ThrowIfCancellationRequested();
            if (bp.Fields.Count < 2) continue;

            // Map field names (case-insensitive) to blueprint fields
            var fieldMap = new Dictionary<string, NativeBlueprintField>(StringComparer.OrdinalIgnoreCase);
            foreach (var f in bp.Fields)
            {
                if (!fieldMap.ContainsKey(f.FieldName))
                    fieldMap[f.FieldName] = f;
            }

            // Pick up to 6 informative records with >= 2 overlapping non-zero fields
            var candidates = new List<(BlueprintRecordFingerprint Record, List<(NativeBlueprintField Field, long Expected)> Constraints)>();
            foreach (var rec in records)
            {
                var constraints = new List<(NativeBlueprintField, long)>();
                foreach (var kv in rec.IntegerFields)
                {
                    if (kv.Value == 0) continue;
                    if (fieldMap.TryGetValue(kv.Key, out var bf) && IsIntegerKind(bf.Kind))
                        constraints.Add((bf, kv.Value));
                }
                if (constraints.Count >= 2)
                {
                    candidates.Add((rec, constraints));
                    if (candidates.Count >= 8) break;
                }
            }
            if (candidates.Count == 0) continue;

            // Sort candidates by most overlapping constraints & highest anchor rarity (largest abs value)
            candidates.Sort((a, b) =>
            {
                int c = b.Constraints.Count.CompareTo(a.Constraints.Count);
                if (c != 0) return c;
                ulong maxA = a.Constraints.Max(x => UnsignedMagnitude(x.Expected));
                ulong maxB = b.Constraints.Max(x => UnsignedMagnitude(x.Expected));
                return maxB.CompareTo(maxA);
            });

            var foundForBp = new List<(int RecIndex, string RecName, ulong BaseAddr, int Overlap)>();
            foreach (var (rec, constraints) in candidates.Take(4))
            {
                cancellation.ThrowIfCancellationRequested();
                // Try top 2 largest-magnitude constraints as anchors in case one field is scaled/transformed in RAM
                var anchors = constraints.OrderByDescending(c => UnsignedMagnitude(c.Expected)).Take(2).ToArray();
                int minOff = bp.Fields.Min(f => f.OffsetBytes);
                int maxEnd = bp.Fields.Max(f => f.OffsetBytes + Numbers.Size(f.Kind));
                if (minOff < 0 || maxEnd - minOff <= 0 || maxEnd - minOff > 0x4000) continue;
                int requiredMatches = constraints.Count <= 2 ? constraints.Count : Math.Max(3, (constraints.Count + 1) / 2);

                foreach (var anchor in anchors)
                {
                    var matchedBases = ScanRegionsForConstraints(
                        memory, regions, anchor.Field, anchor.Expected, constraints, requiredMatches, minOff, maxEnd, cancellation);

                    foreach (var (baseAddr, matchedCount) in matchedBases)
                    {
                        if (!seenBases.Add((bp.Id, baseAddr))) continue;
                        foundForBp.Add((rec.RecordIndex, rec.RecordName, baseAddr, matchedCount));
                        if (foundForBp.Count >= MaxInstancesPerBlueprint) break;
                    }
                    if (foundForBp.Count >= MaxInstancesPerBlueprint) break;
                }
                if (foundForBp.Count >= MaxInstancesPerBlueprint) break;
            }

            if (foundForBp.Count == 0) continue;

            // Infer array stride if two records with distinct indices matched cleanly
            int? inferredStride = null;
            if (foundForBp.Count >= 2)
            {
                var ordered = foundForBp.OrderBy(x => x.RecIndex).ToArray();
                for (int i = 0; i < ordered.Length - 1; i++)
                {
                    int idxDiff = ordered[i + 1].RecIndex - ordered[i].RecIndex;
                    if (idxDiff <= 0) continue;
                    if (ordered[i + 1].BaseAddr <= ordered[i].BaseAddr) continue;
                    ulong byteDiff = ordered[i + 1].BaseAddr - ordered[i].BaseAddr;
                    if (byteDiff % (ulong)idxDiff == 0)
                    {
                        ulong stride = byteDiff / (ulong)idxDiff;
                        if (stride >= (ulong)Math.Max(8, bp.EstimatedMinStride / 2) && stride <= 0x8000)
                        {
                            inferredStride = (int)stride;
                            break;
                        }
                    }
                }
            }

            foreach (var (recIdx, recName, baseAddr, overlap) in foundForBp)
            {
                var boundFields = ReadBlueprintInstanceFields(memory, bp, baseAddr);
                if (boundFields.Count < 2) continue;
                string strideNote = inferredStride is int st ? $" · 数组步长 0x{st:X}" : "";
                results.Add(new BoundBlueprintInstance(
                    bp.Id,
                    bp.Label,
                    string.IsNullOrWhiteSpace(recName) ? $"{bp.Label} #{recIdx}" : recName,
                    baseAddr,
                    inferredStride,
                    boundFields.Count,
                    overlap,
                    $"数据表指纹命中 {overlap} 项官方偏移（零变化定位{strideNote}）",
                    boundFields,
                    RecordIndex: recIdx));
            }
        }

        return results
            .OrderByDescending(r => r.ArrayStrideBytes.HasValue ? 1 : 0)
            .ThenByDescending(r => r.FingerprintOverlapCount)
            .ThenByDescending(r => r.MatchedFieldCount)
            .ToArray();
    }

    /// <summary>
    /// Locates live struct instances matching a blueprint using explicit observed field-name/value pairs.
    /// Strictly read-only.
    /// </summary>
    public static IReadOnlyList<BoundBlueprintInstance> BindByNamedAnchorValues(
        IMemorySource memory,
        IReadOnlyList<NativeStructBlueprint> blueprints,
        IReadOnlyDictionary<string, long> namedValues,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        if (namedValues.Count < 2) return [];
        var single = new BlueprintRecordFingerprint(0, "当前观测实体", namedValues);
        return BindByRecordFingerprints(memory, blueprints, [single], scope, cancellation);
    }

    static ulong UnsignedMagnitude(long v) => v == long.MinValue ? (ulong)long.MaxValue + 1UL : (ulong)Math.Abs(v);

    /// <summary>
    /// Locates live struct instances matching ANY recovered blueprint when the user or HUD provides 2..8
    /// unnamed integer values (for example "817, 185, 255") by checking exact compiler-verified field offset pairs.
    /// Strictly read-only (zero memory writes).
    /// </summary>
    public static IReadOnlyList<BoundBlueprintInstance> BindByUnnamedAnchorValues(
        IMemorySource memory,
        IReadOnlyList<NativeStructBlueprint> blueprints,
        IReadOnlyList<long> observedValues,
        IReadOnlyList<MemoryRegion>? scope = null,
        CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!memory.IsAlive || blueprints.Count == 0 || observedValues.Count < 2) return [];

        var distinctVals = observedValues.Where(v => v != 0).Distinct().OrderByDescending(UnsignedMagnitude).Take(8).ToArray();
        if (distinctVals.Length < 2) return [];

        var regions = CollectReadableRegions(memory, scope);
        if (regions.Count == 0) return [];

        var results = new List<BoundBlueprintInstance>();
        var seenBases = new HashSet<(string, ulong)>();
        long anchorVal = distinctVals[0];
        var otherVals = new HashSet<long>(distinctVals.Skip(1));

        foreach (var bp in blueprints.Where(b => b.GameplayFieldCount >= 2).Take(8))
        {
            cancellation.ThrowIfCancellationRequested();
            var intFields = bp.Fields.Where(f => !f.IsLikelyInternalNoise && IsIntegerKind(f.Kind)).ToArray();
            if (intFields.Length < 2) continue;

            int minOff = intFields.Min(f => f.OffsetBytes);
            int maxEnd = intFields.Max(f => f.OffsetBytes + Numbers.Size(f.Kind));
            if (maxEnd - minOff <= 0 || maxEnd - minOff > 0x4000) continue;

            // Scan for anchorVal at each plausible gameplay field width (Int32 / Int16)
            var widths = intFields.Select(f => f.Kind).Distinct().ToArray();
            byte[] buf = new byte[ChunkBytes];
            byte[] verifyBuf = new byte[maxEnd - minOff];
            ulong scanned = 0;

            foreach (var region in regions)
            {
                if (scanned >= MaxScanBytes || results.Count >= MaxInstancesPerBlueprint) break;
                ulong pos = region.Address;
                ulong regionEnd = region.Address + (ulong)Math.Max(0, region.Length);
                while (pos < regionEnd && scanned < MaxScanBytes && results.Count < MaxInstancesPerBlueprint)
                {
                    cancellation.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min((ulong)ChunkBytes, regionEnd - pos);
                    if (toRead < 4) break;
                    if (!memory.Read(pos, buf, toRead)) { pos += (ulong)toRead; continue; }
                    scanned += (ulong)toRead;

                    foreach (var kind in widths)
                    {
                        int sz = Numbers.Size(kind);
                        int align = sz >= 4 ? 4 : sz;
                        int limit = toRead - sz;
                        var fieldsOfKind = intFields.Where(f => f.Kind == kind).ToArray();
                        for (int i = 0; i <= limit; i += align)
                        {
                            if (!MatchesInteger(buf.AsSpan(i, sz), kind, anchorVal)) continue;
                            ulong hitAddr = pos + (ulong)i;

                            foreach (var anchorField in fieldsOfKind)
                            {
                                if (hitAddr < (ulong)anchorField.OffsetBytes) continue;
                                ulong baseAddr = hitAddr - (ulong)anchorField.OffsetBytes;
                                if (seenBases.Contains((bp.Id, baseAddr))) continue;
                                if (!memory.Read(baseAddr + (ulong)minOff, verifyBuf, verifyBuf.Length)) continue;

                                var matchedVals = new HashSet<long> { anchorVal };
                                foreach (var f in intFields)
                                {
                                    if (f.OffsetBytes == anchorField.OffsetBytes) continue;
                                    int rel = f.OffsetBytes - minOff;
                                    int fsz = Numbers.Size(f.Kind);
                                    if (rel < 0 || rel + fsz > verifyBuf.Length) continue;
                                    long v = ReadInteger(verifyBuf.AsSpan(rel, fsz), f.Kind);
                                    if (otherVals.Contains(v)) matchedVals.Add(v);
                                }

                                int minRequired = distinctVals.Length >= 3 ? Math.Min(3, distinctVals.Length) : 2;
                                if (matchedVals.Count >= minRequired && seenBases.Add((bp.Id, baseAddr)))
                                {
                                    var boundFields = ReadBlueprintInstanceFields(memory, bp, baseAddr);
                                    results.Add(new BoundBlueprintInstance(
                                        bp.Id,
                                        bp.Label,
                                        $"匹配实体 0x{baseAddr:X}",
                                        baseAddr,
                                        null,
                                        boundFields.Count,
                                        matchedVals.Count,
                                        $"精确偏移命中 {matchedVals.Count}/{distinctVals.Length} 项查询值（零猜测官方字段名）",
                                        boundFields));
                                    if (results.Count >= MaxInstancesPerBlueprint) break;
                                }
                            }
                            if (results.Count >= MaxInstancesPerBlueprint) break;
                        }
                    }
                    pos += (ulong)toRead;
                }
            }
        }

        return results
            .OrderByDescending(r => r.FingerprintOverlapCount)
            .ThenByDescending(r => r.MatchedFieldCount)
            .ToArray();
    }

    static long ReadInteger(ReadOnlySpan<byte> bytes, NumberKind kind) => kind switch
    {
        NumberKind.Byte => bytes[0],
        NumberKind.Int16 => BinaryPrimitives.ReadInt16LittleEndian(bytes),
        NumberKind.UInt16 => BinaryPrimitives.ReadUInt16LittleEndian(bytes),
        NumberKind.Int32 => BinaryPrimitives.ReadInt32LittleEndian(bytes),
        NumberKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes),
        _ => 0
    };

    /// <summary>
    /// Detects consecutive-address arithmetic-progression runs (such as framebuffer/tile/scroll-table indices
    /// like 885, 886, 887, 888, 889 moving together by +256) that flood generic change scans.
    /// Returns the set of noisy addresses so ranking can automatically demote them.
    /// </summary>
    public static HashSet<ulong> FindArithmeticNoiseAddresses(
        IReadOnlyList<(ulong Address, long Current, long Previous)> observations,
        int minRunLength = 3)
    {
        var noisy = new HashSet<ulong>();
        if (observations.Count < minRunLength) return noisy;

        var ordered = observations
            .GroupBy(o => o.Address)
            .Select(g => g.First())
            .OrderBy(o => o.Address)
            .ToArray();

        int runStart = 0;
        while (runStart < ordered.Length)
        {
            int runEnd = runStart;
            if (runStart + 1 < ordered.Length)
            {
                ulong addrStep = ordered[runStart + 1].Address - ordered[runStart].Address;
                long valStep = ordered[runStart + 1].Current - ordered[runStart].Current;
                long delta0 = ordered[runStart].Current - ordered[runStart].Previous;
                long delta1 = ordered[runStart + 1].Current - ordered[runStart + 1].Previous;

                // Typical framebuffer/index/coord stride: 2/4/8B spacing, constant arithmetic value step (±1..±64), identical frame delta
                bool stepValid = addrStep is 2 or 4 or 8
                    && valStep is >= -64 and <= 64 and not 0
                    && delta0 == delta1;

                if (stepValid)
                {
                    runEnd = runStart + 1;
                    while (runEnd + 1 < ordered.Length)
                    {
                        ulong nextAddrStep = ordered[runEnd + 1].Address - ordered[runEnd].Address;
                        long nextValStep = ordered[runEnd + 1].Current - ordered[runEnd].Current;
                        long nextDelta = ordered[runEnd + 1].Current - ordered[runEnd + 1].Previous;
                        if (nextAddrStep == addrStep && nextValStep == valStep && nextDelta == delta0)
                            runEnd++;
                        else
                            break;
                    }
                }
            }

            int runLen = runEnd - runStart + 1;
            if (runLen >= minRunLength)
            {
                for (int k = runStart; k <= runEnd; k++)
                    noisy.Add(ordered[k].Address);
                runStart = runEnd + 1;
            }
            else
            {
                runStart++;
            }
        }

        return noisy;
    }

    static List<(ulong BaseAddr, int MatchedCount)> ScanRegionsForConstraints(
        IMemorySource memory,
        List<MemoryRegion> regions,
        NativeBlueprintField anchor,
        long anchorValue,
        List<(NativeBlueprintField Field, long Expected)> constraints,
        int requiredMatches,
        int minOffset,
        int maxEnd,
        CancellationToken cancellation)
    {
        var hits = new List<(ulong, int)>();
        int anchorSize = Numbers.Size(anchor.Kind);
        int align = anchorSize >= 4 ? 4 : anchorSize;
        byte[] buf = new byte[ChunkBytes];
        byte[] verifyBuf = new byte[Math.Max(16, maxEnd - minOffset)];
        ulong scanned = 0;

        foreach (var region in regions)
        {
            if (scanned >= MaxScanBytes || hits.Count >= MaxInstancesPerBlueprint) break;
            ulong pos = region.Address;
            ulong regionEnd = region.Address + (ulong)Math.Max(0, region.Length);

            while (pos < regionEnd && scanned < MaxScanBytes && hits.Count < MaxInstancesPerBlueprint)
            {
                cancellation.ThrowIfCancellationRequested();
                int toRead = (int)Math.Min((ulong)ChunkBytes, regionEnd - pos);
                if (toRead < anchorSize) break;
                if (!memory.Read(pos, buf, toRead))
                {
                    pos += (ulong)toRead;
                    continue;
                }
                scanned += (ulong)toRead;

                int limit = toRead - anchorSize;
                for (int i = 0; i <= limit; i += align)
                {
                    if (!MatchesInteger(buf.AsSpan(i, anchorSize), anchor.Kind, anchorValue))
                        continue;

                    ulong hitAddr = pos + (ulong)i;
                    if (hitAddr < (ulong)anchor.OffsetBytes) continue;
                    ulong baseAddr = hitAddr - (ulong)anchor.OffsetBytes;

                    // Quorum verification: tolerates individual parser-transformed fields while remaining exact on offset geometry
                    int matched = CountMatchingConstraints(memory, baseAddr, minOffset, verifyBuf, constraints);
                    if (matched >= requiredMatches)
                    {
                        hits.Add((baseAddr, matched));
                        if (hits.Count >= MaxInstancesPerBlueprint) break;
                    }
                }

                pos += (ulong)toRead;
            }
        }
        return hits;
    }

    static int CountMatchingConstraints(
        IMemorySource memory,
        ulong baseAddr,
        int minOffset,
        byte[] verifyBuf,
        List<(NativeBlueprintField Field, long Expected)> constraints)
    {
        if (!memory.Read(baseAddr + (ulong)minOffset, verifyBuf, verifyBuf.Length))
            return 0;

        int matched = 0;
        foreach (var (field, expected) in constraints)
        {
            int rel = field.OffsetBytes - minOffset;
            int sz = Numbers.Size(field.Kind);
            if (rel < 0 || rel + sz > verifyBuf.Length) continue;
            if (MatchesInteger(verifyBuf.AsSpan(rel, sz), field.Kind, expected))
                matched++;
        }
        return matched;
    }

    static IReadOnlyList<BoundBlueprintField> ReadBlueprintInstanceFields(
        IMemorySource memory,
        NativeStructBlueprint bp,
        ulong baseAddr)
    {
        var list = new List<BoundBlueprintField>(bp.Fields.Count);
        byte[] small = new byte[8];
        foreach (var f in bp.Fields)
        {
            if (f.IsObjectPointer) continue;
            int sz = Numbers.Size(f.Kind);
            ulong addr = baseAddr + (ulong)f.OffsetBytes;
            if (!memory.Read(addr, small, sz)) continue;
            NumberKind effectiveKind = f.Kind;
            // Detect packed Int16-pair Int32 fields:
            // (a) identical pair e.g. (7 << 16) | 7 = 458759 -> show clean low Int16 = 7
            // (b) small-domain combat/rate pair e.g. critical_range = (5 << 16) | 70 = 327750 -> show clean low Int16 = 70
            if (f.Kind == NumberKind.Int32)
            {
                int raw32 = BinaryPrimitives.ReadInt32LittleEndian(small.AsSpan(0, 4));
                short lo = unchecked((short)(raw32 & 0xFFFF));
                short hi = unchecked((short)((raw32 >> 16) & 0xFFFF));
                bool identicalPair = lo == hi && lo != 0 && Math.Abs((int)lo) <= 999 && (raw32 > 65535 || raw32 < -65535);
                string lowName = f.FieldName.ToLowerInvariant();
                bool smallDomainRate = lowName.Contains("critical", StringComparison.Ordinal)
                    || lowName.Contains("rate", StringComparison.Ordinal)
                    || lowName.Contains("range", StringComparison.Ordinal)
                    || lowName.Contains("speed", StringComparison.Ordinal)
                    || lowName.Contains("move", StringComparison.Ordinal)
                    || lowName.StartsWith("add_", StringComparison.Ordinal);
                bool packedSmallPair = smallDomainRate && raw32 > 65535 && lo is >= 1 and <= 999 && hi is >= 1 and <= 999;
                if (identicalPair || packedSmallPair)
                {
                    effectiveKind = NumberKind.Int16;
                    sz = 2;
                }
            }
            string formatted = Numbers.Format(small.AsSpan(0, sz), effectiveKind);
            list.Add(new BoundBlueprintField(
                f.FieldName, f.Category, f.OffsetBytes, addr, effectiveKind,
                formatted, f.IsLikelyGameplay, f.IsLikelyInternalNoise));
        }
        return list;
    }

    static List<MemoryRegion> CollectReadableRegions(IMemorySource memory, IReadOnlyList<MemoryRegion>? scope)
    {
        var regions = new List<MemoryRegion>();
        IEnumerable<MemoryRegion> source = scope
            ?? (memory is NativeMemorySource native ? native.RegionsWithGameModules() : memory.Regions());
        foreach (var r in source)
        {
            if (r.Length <= 0 || r.Length > 128 * 1024 * 1024) continue;
            regions.Add(r);
        }
        // Prioritize smaller writable/module data regions first (where static tables & game data live)
        regions.Sort((a, b) => a.Length.CompareTo(b.Length));
        return regions;
    }

    static bool IsIntegerKind(NumberKind kind) =>
        kind is NumberKind.Byte or NumberKind.Int16 or NumberKind.UInt16 or NumberKind.Int32 or NumberKind.Int64;

    static bool MatchesInteger(ReadOnlySpan<byte> bytes, NumberKind kind, long expected) => kind switch
    {
        NumberKind.Byte => expected is >= 0 and <= 255 && bytes[0] == (byte)expected,
        NumberKind.Int16 => expected is >= short.MinValue and <= short.MaxValue && BinaryPrimitives.ReadInt16LittleEndian(bytes) == (short)expected,
        NumberKind.UInt16 => expected is >= 0 and <= ushort.MaxValue && BinaryPrimitives.ReadUInt16LittleEndian(bytes) == (ushort)expected,
        NumberKind.Int32 => expected is >= int.MinValue and <= int.MaxValue && BinaryPrimitives.ReadInt32LittleEndian(bytes) == (int)expected,
        NumberKind.Int64 => BinaryPrimitives.ReadInt64LittleEndian(bytes) == expected,
        _ => false
    };

    /// <summary>
    /// Cross-game generic companion-object enricher: given live bound entity instances (e.g. engine entity structs),
    /// follows bidirectional wrapper/companion C++ pointers verified by back-pointer + vtable consistency, then binds:
    /// (1) exact struct member offsets recovered from gameplay message-global xrefs (e.g. Money), and
    /// (2) 1-hop active equipped-item/weapon pointer + indexed reserve-ammo array from compiler reflection tables.
    /// Strictly read-only (zero memory writes).
    /// </summary>
    public static IReadOnlyList<BoundBlueprintInstance> EnrichWithCompanionObjects(
        IMemorySource memory,
        IReadOnlyList<BoundBlueprintInstance> instances,
        NativeCodeStructAnalysis? code,
        CancellationToken cancellation = default)
    {
        if (instances.Count == 0 || code is null || !memory.IsAlive) return instances;
        int ptrWidth = code.PointerWidthBytes == 8 ? 8 : 4;
        var hints = code.MessageFieldHints ?? [];
        var tableBps = code.Blueprints.Where(b => b.BaseRegister == "table").ToArray();
        if (hints.Count == 0 && tableBps.Length == 0) return instances;

        var enriched = new List<BoundBlueprintInstance>(instances.Count);
        var byBp = instances.GroupBy(i => i.BlueprintId).ToList();
        var updatedByBase = new Dictionary<(string BpId, ulong BaseAddr), BoundBlueprintInstance>();

        foreach (var group in byBp)
        {
            cancellation.ThrowIfCancellationRequested();
            var list = group.ToList();
            if (!TryLocateCompanionLinks(memory, list, ptrWidth, out int delta, out var links) || links.Count == 0)
                continue;

            var extraByBase = new Dictionary<ulong, List<BoundBlueprintField>>();
            var extraNotesByBase = new Dictionary<ulong, List<string>>();
            foreach (var link in links)
            {
                extraByBase[link.Instance.BaseAddress] = [];
                extraNotesByBase[link.Instance.BaseAddress] = [];
            }

            // 1. Bind message-xref gameplay field hints (e.g. Money @ +0x1CC) validated across companion siblings
            var existingFieldNames = new HashSet<string>(
                list[0].Fields.Select(f => f.FieldName), StringComparer.OrdinalIgnoreCase);
            foreach (var hint in hints.OrderByDescending(h => h.HitCount))
            {
                if (existingFieldNames.Contains(hint.FieldName)) continue;
                var reads = new List<(CompanionLink Link, int Value, string Formatted)>();
                bool allPlausible = true;
                bool anyPositive = false;
                byte[] b4 = new byte[4];
                foreach (var link in links)
                {
                    ulong addr = link.CompanionAddress + (ulong)hint.OffsetBytes;
                    if (!memory.Read(addr, b4, 4)) { allPlausible = false; break; }
                    int v = BinaryPrimitives.ReadInt32LittleEndian(b4);
                    if (v < 0 || v > 10_000_000 || IsLikelyModulePointer(memory, v))
                    {
                        allPlausible = false;
                        break;
                    }
                    if (v > 0) anyPositive = true;
                    reads.Add((link, v, Numbers.Format(b4, hint.Kind)));
                }
                if (!allPlausible || !anyPositive) continue;

                existingFieldNames.Add(hint.FieldName);
                foreach (var (link, _, fmt) in reads)
                {
                    extraByBase[link.Instance.BaseAddress].Add(new BoundBlueprintField(
                        hint.FieldName,
                        hint.Category,
                        hint.OffsetBytes,
                        link.CompanionAddress + (ulong)hint.OffsetBytes,
                        hint.Kind,
                        fmt,
                        IsLikelyGameplay: true,
                        IsLikelyInternalNoise: false,
                        GuardVptrAddress: link.CompanionAddress,
                        ExpectedVftable: link.VftableAddress));
                    extraNotesByBase[link.Instance.BaseAddress].Add($"{hint.FieldName}={fmt}");
                }
            }

            // 2. Follow 1-hop active item/weapon pointer + indexed reserve array from reflection tables
            if (tableBps.Length >= 2)
            {
                TryBindActiveSubObjectFields(memory, links, tableBps, ptrWidth, extraByBase, extraNotesByBase);
            }

            foreach (var link in links)
            {
                var extras = extraByBase[link.Instance.BaseAddress];
                if (extras.Count == 0) continue;
                var mergedFields = new List<BoundBlueprintField>(extras.Count + link.Instance.Fields.Count);
                mergedFields.AddRange(extras);
                mergedFields.AddRange(link.Instance.Fields);
                string extraSummary = string.Join(", ", extraNotesByBase[link.Instance.BaseAddress].Take(3));
                updatedByBase[(link.Instance.BlueprintId, link.Instance.BaseAddress)] = link.Instance with
                {
                    MatchedFieldCount = mergedFields.Count,
                    Evidence = $"{link.Instance.Evidence} · 伴生对象自动联动({extraSummary})",
                    Fields = mergedFields
                };
            }
        }

        foreach (var inst in instances)
        {
            enriched.Add(updatedByBase.TryGetValue((inst.BlueprintId, inst.BaseAddress), out var upd) ? upd : inst);
        }
        return enriched;
    }

    readonly record struct CompanionLink(BoundBlueprintInstance Instance, ulong CompanionAddress, ulong VftableAddress);

    static bool TryLocateCompanionLinks(
        IMemorySource memory,
        List<BoundBlueprintInstance> group,
        int ptrWidth,
        out int bestDelta,
        out List<CompanionLink> bestLinks)
    {
        bestDelta = 0;
        bestLinks = [];
        int[] deltas = [-ptrWidth, -2 * ptrWidth, ptrWidth, -3 * ptrWidth, 2 * ptrWidth, -4 * ptrWidth, 3 * ptrWidth, -6 * ptrWidth, -8 * ptrWidth];
        byte[] pbuf = new byte[ptrWidth];
        byte[] headBuf = new byte[0x24];
        bool hasModules = memory.Modules.Count > 0;

        foreach (int delta in deltas)
        {
            var candidates = new List<CompanionLink>();
            foreach (var inst in group)
            {
                if (delta < 0 && inst.BaseAddress < (ulong)(-delta)) continue;
                ulong ptrSlot = delta < 0 ? inst.BaseAddress - (ulong)(-delta) : inst.BaseAddress + (ulong)delta;
                if (!memory.Read(ptrSlot, pbuf, ptrWidth)) continue;
                ulong priv = ptrWidth == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(pbuf) : BinaryPrimitives.ReadUInt64LittleEndian(pbuf);
                if (priv < 0x10000UL || (priv & (ulong)(ptrWidth - 1)) != 0) continue;
                if (!memory.Read(priv, headBuf, headBuf.Length)) continue;

                ulong vptr = ptrWidth == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(headBuf) : BinaryPrimitives.ReadUInt64LittleEndian(headBuf);
                if (vptr < 0x10000UL) continue;
                if (hasModules && !IsLikelyModulePointer(memory, (long)vptr)) continue;

                // Require exact bidirectional back-pointer inside companion object header [ptrWidth..0x20]
                bool hasBackPtr = false;
                for (int off = ptrWidth; off + ptrWidth <= headBuf.Length; off += ptrWidth)
                {
                    ulong back = ptrWidth == 4
                        ? BinaryPrimitives.ReadUInt32LittleEndian(headBuf.AsSpan(off, 4))
                        : BinaryPrimitives.ReadUInt64LittleEndian(headBuf.AsSpan(off, 8));
                    if (back == inst.BaseAddress) { hasBackPtr = true; break; }
                }
                if (hasBackPtr)
                    candidates.Add(new CompanionLink(inst, priv, vptr));
            }

            if (candidates.Count == 0) continue;
            // Group by owner module base rather than exact vtable address so C++ inheritance hierarchies in the
            // same game logic DLL (e.g. human Player base class + AI Bot subclass) stay linked together!
            var dominant = hasModules
                ? candidates.GroupBy(c => FindModuleBaseForAddress(memory, c.VftableAddress))
                    .OrderByDescending(g => g.Count())
                    .First()
                    .ToList()
                : candidates;
            int minRequired = group.Count >= 2 ? 2 : 1;
            if (dominant.Count >= minRequired && dominant.Count > bestLinks.Count)
            {
                bestDelta = delta;
                bestLinks = dominant;
            }
        }
        return bestLinks.Count > 0;
    }

    static ulong FindModuleBaseForAddress(IMemorySource memory, ulong addr)
    {
        return TryFindModuleRangeForAddress(memory, addr, out ulong modBase, out _) ? modBase : 0;
    }

    static bool TryFindModuleRangeForAddress(IMemorySource memory, ulong addr, out ulong modBase, out ulong modEnd)
    {
        foreach (var m in memory.Modules)
        {
            if (m.Length > 0 && addr >= m.Address && addr < m.Address + (ulong)m.Length)
            {
                modBase = m.Address;
                modEnd = m.Address + (ulong)m.Length;
                return true;
            }
        }
        modBase = 0;
        modEnd = 0;
        return false;
    }

    static void TryBindActiveSubObjectFields(
        IMemorySource memory,
        List<CompanionLink> links,
        NativeStructBlueprint[] tableBps,
        int ptrWidth,
        Dictionary<ulong, List<BoundBlueprintField>> extraByBase,
        Dictionary<ulong, List<string>> extraNotesByBase)
    {
        bool hasModules = memory.Modules.Count > 0;
        byte[] pbuf = new byte[ptrWidth];
        byte[] vbuf = new byte[ptrWidth];
        byte[] i4 = new byte[4];

        // Candidate owner reflection blueprints containing an active/equipped object pointer
        var ownerCandidates = tableBps
            .Select(bp => new
            {
                Blueprint = bp,
                ActivePtr = bp.Fields
                    .Where(f => f.IsObjectPointer)
                    .OrderByDescending(f => ScoreActivePtrName(f.FieldName))
                    .FirstOrDefault(f => ScoreActivePtrName(f.FieldName) > 0)
            })
            .Where(x => x.ActivePtr is not null)
            .OrderByDescending(x => ScoreActivePtrName(x.ActivePtr!.FieldName))
            .ThenByDescending(x => x.Blueprint.Fields.Count)
            .ToArray();

        // Candidate sub-object blueprints (e.g. weapon/equipment with clip/ammo scalar)
        var subCandidates = tableBps
            .Select(bp => new
            {
                Blueprint = bp,
                ClipField = bp.Fields.FirstOrDefault(f => !f.IsObjectPointer && f.Kind == NumberKind.Int32
                    && f.ArrayCount == 1 && IsClipLikeField(f.FieldName)),
                AmmoTypeField = bp.Fields.FirstOrDefault(f => !f.IsObjectPointer && f.Kind == NumberKind.Int32
                    && f.ArrayCount == 1 && IsAmmoTypeIndexField(f.FieldName))
            })
            .Where(x => x.ClipField is not null)
            .ToArray();

        if (ownerCandidates.Length == 0 || subCandidates.Length == 0) return;

        foreach (var owner in ownerCandidates)
        {
            var ptrField = owner.ActivePtr!;
            // Check how many companion objects have a valid sub-object pointer at ptrField.OffsetBytes
            var subLinks = new List<(CompanionLink Link, ulong SubAddr, ulong SubVptr)>();
            foreach (var link in links)
            {
                if (!memory.Read(link.CompanionAddress + (ulong)ptrField.OffsetBytes, pbuf, ptrWidth)) continue;
                ulong sub = ptrWidth == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(pbuf) : BinaryPrimitives.ReadUInt64LittleEndian(pbuf);
                if (sub < 0x10000UL || (sub & (ulong)(ptrWidth - 1)) != 0 || sub == link.CompanionAddress) continue;
                if (!memory.Read(sub, vbuf, ptrWidth)) continue;
                ulong subVptr = ptrWidth == 4 ? BinaryPrimitives.ReadUInt32LittleEndian(vbuf) : BinaryPrimitives.ReadUInt64LittleEndian(vbuf);
                if (subVptr < 0x10000UL || (hasModules && !IsLikelyModulePointer(memory, (long)subVptr))) continue;
                subLinks.Add((link, sub, subVptr));
            }
            if (subLinks.Count == 0) continue;

            // Match against the best sub-object blueprint
            foreach (var subBp in subCandidates)
            {
                if (subBp.Blueprint.Id == owner.Blueprint.Id) continue;
                var clipField = subBp.ClipField!;
                int validClipCount = 0;
                foreach (var (_, subAddr, _) in subLinks)
                {
                    if (!memory.Read(subAddr + (ulong)clipField.OffsetBytes, i4, 4)) continue;
                    int clipVal = BinaryPrimitives.ReadInt32LittleEndian(i4);
                    if (clipVal is >= -1 and <= 500) validClipCount++;
                }
                if (validClipCount == 0) continue;

                // Locate optional indexed reserve ammo array on the owner blueprint (e.g. m_rgAmmo[32])
                var ammoArrayField = owner.Blueprint.Fields.FirstOrDefault(f =>
                    !f.IsObjectPointer && f.Kind == NumberKind.Int32 && f.ArrayCount >= 8
                    && (f.FieldName.Contains("ammo", StringComparison.OrdinalIgnoreCase)
                        || f.FieldName.Contains("bullet", StringComparison.OrdinalIgnoreCase)));

                bool boundAny = false;
                foreach (var (link, subAddr, subVptr) in subLinks)
                {
                    TryFindModuleRangeForAddress(memory, subVptr, out ulong subModBase, out ulong subModEnd);
                    ulong ptrSlotAddr = link.CompanionAddress + (ulong)ptrField.OffsetBytes;

                    if (memory.Read(subAddr + (ulong)clipField.OffsetBytes, i4, 4))
                    {
                        int clipVal = BinaryPrimitives.ReadInt32LittleEndian(i4);
                        if (clipVal is >= 0 and <= 500)
                        {
                            string fmt = Numbers.Format(i4, NumberKind.Int32);
                            var clipResolver = new DynamicAddressResolver(
                                PointerSlotAddress: ptrSlotAddr,
                                PointerWidthBytes: ptrWidth,
                                MemberOffset: clipField.OffsetBytes,
                                GuardModuleBase: subModBase,
                                GuardModuleEnd: subModEnd,
                                MinValidInt32: 0);
                            extraByBase[link.Instance.BaseAddress].Add(new BoundBlueprintField(
                                clipField.FieldName,
                                "combat",
                                clipField.OffsetBytes,
                                subAddr + (ulong)clipField.OffsetBytes,
                                NumberKind.Int32,
                                fmt,
                                IsLikelyGameplay: true,
                                IsLikelyInternalNoise: false,
                                GuardVptrAddress: subAddr,
                                ExpectedVftable: subVptr,
                                DynamicResolver: clipResolver));
                            extraNotesByBase[link.Instance.BaseAddress].Add($"{clipField.FieldName}={fmt}");
                            boundAny = true;
                        }
                    }

                    if (ammoArrayField is not null && subBp.AmmoTypeField is not null
                        && memory.Read(subAddr + (ulong)subBp.AmmoTypeField.OffsetBytes, i4, 4))
                    {
                        int ammoIdx = BinaryPrimitives.ReadInt32LittleEndian(i4);
                        if (ammoIdx >= 0 && ammoIdx < ammoArrayField.ArrayCount)
                        {
                            int elemOffset = ammoArrayField.OffsetBytes + ammoIdx * 4;
                            ulong elemAddr = link.CompanionAddress + (ulong)elemOffset;
                            if (memory.Read(elemAddr, i4, 4))
                            {
                                int reserveVal = BinaryPrimitives.ReadInt32LittleEndian(i4);
                                if (reserveVal is >= 0 and <= 99_999)
                                {
                                    string fmt = Numbers.Format(i4, NumberKind.Int32);
                                    string fieldName = $"{ammoArrayField.FieldName}[{ammoIdx}]";
                                    var ammoResolver = new DynamicAddressResolver(
                                        PointerSlotAddress: ptrSlotAddr,
                                        PointerWidthBytes: ptrWidth,
                                        MemberOffset: subBp.AmmoTypeField.OffsetBytes,
                                        GuardModuleBase: subModBase,
                                        GuardModuleEnd: subModEnd,
                                        ArrayBaseAddress: link.CompanionAddress + (ulong)ammoArrayField.OffsetBytes,
                                        ArrayCount: ammoArrayField.ArrayCount,
                                        ElementSize: 4);
                                    extraByBase[link.Instance.BaseAddress].Add(new BoundBlueprintField(
                                        fieldName,
                                        "equipment",
                                        elemOffset,
                                        elemAddr,
                                        NumberKind.Int32,
                                        fmt,
                                        IsLikelyGameplay: true,
                                        IsLikelyInternalNoise: false,
                                        GuardVptrAddress: link.CompanionAddress,
                                        ExpectedVftable: link.VftableAddress,
                                        DynamicResolver: ammoResolver));
                                    extraNotesByBase[link.Instance.BaseAddress].Add($"{fieldName}={fmt}");
                                    boundAny = true;
                                }
                            }
                        }
                    }
                }
                if (boundAny) return;
            }
        }
    }

    static int ScoreActivePtrName(string name)
    {
        string low = name.ToLowerInvariant();
        if (low.Contains("active") && (low.Contains("item") || low.Contains("weapon") || low.Contains("gun"))) return 10;
        if (low.Contains("current") && (low.Contains("item") || low.Contains("weapon"))) return 9;
        if (low.Contains("equip") && (low.Contains("item") || low.Contains("weapon"))) return 8;
        if (low.Contains("weapon")) return 4;
        return 0;
    }

    static bool IsClipLikeField(string name)
    {
        string low = name.ToLowerInvariant();
        return low.Contains("clip") || low == "m_iammo" || low == "cur_ammo" || low == "ammo_in_clip";
    }

    static bool IsAmmoTypeIndexField(string name)
    {
        string low = name.ToLowerInvariant();
        return low.Contains("ammotype") || low.Contains("ammo_type") || low.Contains("primaryammo");
    }
}
