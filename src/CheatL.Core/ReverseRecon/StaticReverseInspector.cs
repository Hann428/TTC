// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using CheatL.Core.DataTables;
using CheatL.Core.GamePacks;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.ReverseRecon;

/// <summary>
/// Unified strictly read-only, zero-execution static reverse-engineering &amp; archive reconnaissance facade.
/// Consolidates BinaryProtectionInspector, PeStaticReconInspector, GamePackIndexer, GameMakerDataWinInspector,
/// ECMA-335/IL2CPP symbol lookup, GameDataTableDiscovery, and numeric encoding trap synthesis with bounded LRU caching.
/// </summary>
public sealed class StaticReverseInspector : IStaticReverseInspector
{
    public const int MaxSliceBytes = 8192;
    const int MaxCacheEntries = 8;
    const uint Il2CppMagic = 0xFAB11BAFu;

    sealed record CacheKey(string NormalizedExe, long LastWriteTicks, long FileLength);

    readonly object cacheGate = new();
    readonly LinkedList<(CacheKey Key, BinaryStructureSummary Report)> capabilityCache = new();
    readonly GamePackIndexer packIndexer;

    public StaticReverseInspector(GamePackIndexer? customPackIndexer = null)
    {
        packIndexer = customPackIndexer ?? new GamePackIndexer();
    }

    public Task<GameCapabilityReport> InspectCapabilitiesAsync(
        string executablePath,
        IReadOnlyList<ModuleInfo>? loadedModules = null,
        CancellationToken ct = default)
    {
        return Task.Run(() => InspectCapabilitiesCore(executablePath, loadedModules, ct), ct);
    }

    public GameCapabilityReport InspectCapabilities(
        string executablePath,
        IReadOnlyList<ModuleInfo>? loadedModules = null,
        CancellationToken ct = default) =>
        InspectCapabilitiesCore(executablePath, loadedModules, ct);

    GameCapabilityReport InspectCapabilitiesCore(
        string executablePath,
        IReadOnlyList<ModuleInfo>? loadedModules,
        CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
        {
            return new GameCapabilityReport(
                "<UNAVAILABLE>", Path.GetFileName(executablePath ?? ""), "Unknown", "unknown", "",
                [], [], [], [], [], [], ["CeScan"], ["未提供有效的本地可执行文件路径。"], sw.ElapsedMilliseconds);
        }

        string normalizedExe;
        try
        {
            normalizedExe = SavePaths.Normalize(executablePath);
            SavePaths.CheckLinks(normalizedExe);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new GameCapabilityReport(
                "<UNAVAILABLE>", Path.GetFileName(executablePath), "Unknown", "unknown", "",
                [], [], [], [], [], [], ["CeScan"], ["目标路径不受支持（网络路径或符号链接/重解析点），已拒绝静态扫描。"], sw.ElapsedMilliseconds);
        }
        ct.ThrowIfCancellationRequested();
        string gameRoot = GamePackIndexer.ResolveGameRootFromExecutable(normalizedExe)
            ?? Path.GetDirectoryName(normalizedExe)!;
        string exeName = Path.GetFileName(normalizedExe);

        // 1. PE static structure
        // Only the PE summary belongs to the executable. Assets, saves and providers change independently.
        BinaryStructureSummary peInfo;
        try
        {
            var file = new FileInfo(normalizedExe);
            var key = new CacheKey(normalizedExe, file.LastWriteTimeUtc.Ticks, file.Length);
            if (loadedModules == null && TryGetCached(key, out var cached)) peInfo = cached;
            else
            {
                peInfo = PeStaticReconInspector.InspectBinary(normalizedExe, ct);
                if (loadedModules == null && peInfo.Sections.Count != 0) PutCached(key, peInfo);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new GameCapabilityReport("<UNAVAILABLE>", exeName, "Unknown", "unknown", "",
                [], [], [], [], [], [], [], ["文件已变更或暂时无法访问。"], sw.ElapsedMilliseconds);
        }

        // 2. Protection / Anti-Cheat / ACTk / Encrypted archive preflight
        var protections = BinaryProtectionInspector.InspectAll(normalizedExe, gameRoot, loadedModules, peInfo.Sections);

        // 3. Available GamePack providers (fast source discovery only — no heavy full decompression here)
        var discoveryBudget = new GamePackIndexBudget(MaxPacks: 6, MaxTimeMs: 1200);
        var activeProviders = new List<string>();
        foreach (var provider in packIndexer.Providers)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (provider.DiscoverSources(gameRoot, discoveryBudget, ct).Count > 0)
                    activeProviders.Add(provider.ProviderId);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { }
        }

        // 3b. Check if Unreal Engine IoStore (.utoc/.ucas) containers are present (strictly read-only metadata)
        var ioStoreSummaries = new List<UnrealIoStoreSummary>();
        try
        {
            foreach (string utoc in UnrealIoStoreInspector.DiscoverUtocFiles(gameRoot, maxFiles: 6, ct))
            {
                var summary = UnrealIoStoreInspector.InspectFile(utoc, maxSamplePaths: 16, ct);
                if (summary != null) ioStoreSummaries.Add(summary);
            }
            if (ioStoreSummaries.Count > 0)
                activeProviders.Add("builtin.unreal.iostore");
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // 3c. Check if on-demand managed IL -> C# decompilation is available (Unity Mono / Godot C# / MonoGame / .NET)
        if (ManagedMethodDecompiler.HasDecompilableManagedAssemblies(normalizedExe, gameRoot))
            activeProviders.Add("managed_il_decompiler");

        // 4. Canonical engine + sub-engine classification
        var (engineFamily, subEngine, embeddedVms) = ClassifyEngineAndVms(normalizedExe, gameRoot, peInfo, activeProviders);

        // 5. Data tables & saves quick presence check (strictly bounded)
        var dataTableFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var tables = GameDataTableDiscovery.Discover(gameRoot, ct, TimeSpan.FromMilliseconds(350)).Candidates;
            foreach (var t in tables) dataTableFormats.Add(t.Format.ToString());
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        var saveFormats = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var saves = SaveFileLocator.FindForExecutable(normalizedExe, cancellationToken: ct);
            foreach (var s in saves.Where(s => IsPathInsideRoot(gameRoot, s)))
            {
                string ext = Path.GetExtension(s).TrimStart('.').ToLowerInvariant();
                if (ext.Length > 0) saveFormats.Add(ext);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }
        ct.ThrowIfCancellationRequested();

        // 6. Synthesize numeric encoding hints & recommended routes
        var numericHints = SynthesizeNumericHints(engineFamily, subEngine, embeddedVms, protections);
        var routes = SynthesizeRecommendedRoutes(engineFamily, protections, activeProviders, dataTableFormats, saveFormats);
        var limitations = SynthesizeLimitations(engineFamily, protections, peInfo);
        if (ioStoreSummaries.Count > 0)
        {
            var limList = new List<string>(limitations);
            int encCount = ioStoreSummaries.Count(s => s.IsEncrypted);
            int indexedTotal = ioStoreSummaries.Sum(s => s.IndexedFileCount);
            var methods = ioStoreSummaries.SelectMany(s => s.CompressionMethods).Distinct(StringComparer.OrdinalIgnoreCase).Take(4).ToArray();
            string codecInfo = methods.Length > 0 ? $"，压缩算法：{string.Join("/", methods)}" : "";
            if (encCount > 0)
                limList.Add($"检出 {ioStoreSummaries.Count} 份 UE IoStore (.utoc/.ucas) 容器（其中 {encCount} 份已加密{codecInfo}）；工具仅读取容器头元数据、不提供解密能力，请优先走实时反射或类 CE。");
            else
                limList.Add($"检出 {ioStoreSummaries.Count} 份未加密 UE IoStore (.utoc/.ucas) 容器（共索引 {indexedTotal} 条虚拟路径{codecInfo}），可通过 ttc_list_pack_entries 查看只读目录清单。");
            limitations = limList;
        }

        var report = new GameCapabilityReport(
            "<GAME_ROOT>",
            exeName,
            peInfo.Arch,
            engineFamily,
            subEngine,
            embeddedVms.Order(StringComparer.Ordinal).ToArray(),
            protections,
            numericHints,
            activeProviders.Distinct().Order(StringComparer.Ordinal).ToArray(),
            dataTableFormats.Order(StringComparer.Ordinal).ToArray(),
            saveFormats.Order(StringComparer.Ordinal).ToArray(),
            routes,
            limitations,
            sw.ElapsedMilliseconds);

        return report;
    }

    public Task<PackEntryListing> ListPackEntriesAsync(
        string executablePath,
        string? query = null,
        string? extensionFilter = null,
        int maxResults = 40,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            maxResults = Math.Clamp(maxResults, 1, 50);
            string? gameRoot = ResolveSafeGameRoot(executablePath);
            if (gameRoot == null)
                return new PackEntryListing("<UNAVAILABLE>", query ?? "", [], 0, [], false, "无法定位有效游戏根目录。");

            string q = (query ?? "").Trim();
            string extFilter = (extensionFilter ?? "").Trim().ToLowerInvariant();
            if (extFilter.Length > 0 && !extFilter.StartsWith('.')) extFilter = "." + extFilter;

            var budget = new GamePackIndexBudget(MaxPacks: 12, MaxEntriesPerPack: 1024, MaxTimeMs: 2000);
            var activeProviders = new List<string>();
            var matches = new List<PackEntrySummary>(maxResults);
            int totalMatched = 0;
            bool truncated = false;

            foreach (var provider in packIndexer.Providers)
            {
                ct.ThrowIfCancellationRequested();
                IReadOnlyList<string> sources;
                try { sources = provider.DiscoverSources(gameRoot, budget, ct); }
                catch { continue; }
                if (sources.Count == 0) continue;
                activeProviders.Add(provider.ProviderId);

                foreach (string src in sources)
                {
                    string relPack = MakeRedactedRelativePath(gameRoot, src);
                    try
                    {
                        provider.CollectEntries(src, budget, (entry, _) =>
                        {
                            if (extFilter.Length > 0 && !entry.EntryPath.EndsWith(extFilter, StringComparison.OrdinalIgnoreCase))
                                return true;
                            if (q.Length > 0 && !entry.EntryPath.Contains(q, StringComparison.OrdinalIgnoreCase))
                                return true;
                            totalMatched++;
                            if (matches.Count < maxResults)
                            {
                                matches.Add(new PackEntrySummary(
                                    relPack,
                                    entry.EntryPath,
                                    entry.UncompressedBytes,
                                    entry.Format.ToString(),
                                    provider.ProviderId));
                            }
                            else
                            {
                                truncated = true;
                            }
                            return totalMatched < 500;
                        }, ct);
                    }
                    catch { }
                }
            }

            // Also surface virtual path listings from unencrypted indexed Unreal IoStore (.utoc) containers
            if (totalMatched < 500)
            {
                try
                {
                    var utocs = UnrealIoStoreInspector.DiscoverUtocFiles(gameRoot, maxFiles: 6, ct);
                    foreach (string utoc in utocs)
                    {
                        if (totalMatched >= 500) break;
                        var summary = UnrealIoStoreInspector.InspectFile(utoc, maxSamplePaths: 128, ct);
                        if (summary == null || summary.IsEncrypted || summary.SamplePaths.Count == 0) continue;
                        if (!activeProviders.Contains("builtin.unreal.iostore"))
                            activeProviders.Add("builtin.unreal.iostore");
                        string relPack = MakeRedactedRelativePath(gameRoot, utoc);
                        foreach (string sp in summary.SamplePaths)
                        {
                            if (extFilter.Length > 0 && !sp.EndsWith(extFilter, StringComparison.OrdinalIgnoreCase))
                                continue;
                            if (q.Length > 0 && !sp.Contains(q, StringComparison.OrdinalIgnoreCase))
                                continue;
                            totalMatched++;
                            if (matches.Count < maxResults)
                                matches.Add(new PackEntrySummary(relPack, sp, 0, "IoStoreIndex", "builtin.unreal.iostore"));
                            else
                                truncated = true;
                            if (totalMatched >= 500) break;
                        }
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }

            return new PackEntryListing("<GAME_ROOT>", q, activeProviders, totalMatched, matches, truncated);
        }, ct);
    }

    public Task<PackEntrySlice> ReadPackEntrySliceAsync(
        string executablePath,
        string packRelativePath,
        string entryPath,
        int offsetBytes = 0,
        int maxBytes = 4096,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            offsetBytes = Math.Max(0, offsetBytes);
            maxBytes = Math.Clamp(maxBytes, 64, MaxSliceBytes);
            string? gameRoot = ResolveSafeGameRoot(executablePath);
            if (gameRoot == null)
                return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", "无效游戏根目录。");
            if (string.IsNullOrWhiteSpace(packRelativePath) || string.IsNullOrWhiteSpace(entryPath))
                return new PackEntrySlice(packRelativePath ?? "", entryPath ?? "", offsetBytes, 0, true, "", "包路径与条目路径不能为空。");

            string normalizedRel = packRelativePath.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            if (normalizedRel.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(normalizedRel))
                return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", "拒绝越界或绝对包路径。");

            string targetPackFull = normalizedRel == "." ? gameRoot : Path.GetFullPath(Path.Combine(gameRoot, normalizedRel));
            if (!IsPathInsideRoot(gameRoot, targetPackFull))
                return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", "目标路径超出游戏根目录，已拒绝。");
            try { SavePaths.CheckLinks(targetPackFull); }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
            {
                return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", "拒绝读取符号链接或不可访问的资源包。");
            }

            var budget = new GamePackIndexBudget(MaxPacks: 16, MaxEntriesPerPack: 2048, MaxEntryBytes: 1024 * 1024, MaxTimeMs: 2500);
            string normTargetEntry = entryPath.Replace('\\', '/').TrimStart('/');

            foreach (var provider in packIndexer.Providers)
            {
                ct.ThrowIfCancellationRequested();
                IReadOnlyList<string> sources;
                try { sources = provider.DiscoverSources(gameRoot, budget, ct); }
                catch { continue; }

                string? matchedSrc = sources.FirstOrDefault(s =>
                    string.Equals(Path.GetFullPath(s), targetPackFull, StringComparison.OrdinalIgnoreCase));
                if (matchedSrc == null) continue;

                PackEntrySlice? sliceResult = null;
                try
                {
                    provider.CollectEntries(matchedSrc, budget, (entry, openStream) =>
                    {
                        string cur = entry.EntryPath.Replace('\\', '/').TrimStart('/');
                        if (!cur.Equals(normTargetEntry, StringComparison.OrdinalIgnoreCase))
                            return true;

                        using var stream = openStream();
                        if (offsetBytes >= budget.MaxEntryBytes)
                        {
                            sliceResult = new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "");
                            return false;
                        }
                        int readCap = (int)Math.Min((long)budget.MaxEntryBytes, (long)offsetBytes + maxBytes + 1L);
                        byte[] all = ReadBoundedBytes(stream, readCap);
                        if (offsetBytes >= all.Length)
                        {
                            sliceResult = new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "");
                            return false;
                        }
                        int take = Math.Min(maxBytes, all.Length - offsetBytes);
                        bool eof = offsetBytes + take >= all.Length;
                        string text = Encoding.UTF8.GetString(all, offsetBytes, take);
                        sliceResult = new PackEntrySlice(packRelativePath, entryPath, offsetBytes, take, eof, text);
                        return false;
                    }, ct);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                {
                    return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", $"读取条目失败：{ex.Message}");
                }

                if (sliceResult != null) return sliceResult;
            }

            return new PackEntrySlice(packRelativePath, entryPath, offsetBytes, 0, true, "", "未在受支持的只读包中找到指定条目。");
        }, ct);
    }

    public Task<StaticSymbolSearchResult> SearchSymbolsAsync(
        string executablePath,
        string query,
        string scope = "all",
        int maxResults = 30,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string q = (query ?? "").Trim();
            string sc = (scope ?? "all").Trim().ToLowerInvariant();
            maxResults = Math.Clamp(maxResults, 1, 40);
            if (q.Length < 2)
                return new StaticSymbolSearchResult(q, sc, 0, [], false, "检索词至少 2 个字符。");
            string? gameRoot = ResolveSafeGameRoot(executablePath);
            if (gameRoot == null)
                return new StaticSymbolSearchResult(q, sc, 0, [], false, "无效游戏路径。");

            var matches = new List<StaticSymbolMatch>(maxResults);
            int sources = 0;
            bool truncated = false;

            void Emit(StaticSymbolMatch m)
            {
                if (matches.Count < maxResults) matches.Add(m);
                else truncated = true;
            }

            // 1. GameMaker data.win (OBJT, VARI, SCPT, CODE, STRG)
            string? dataWin = GameMakerDataWinInspector.TryLocateDataWin(executablePath);
            if (dataWin != null && matches.Count < maxResults)
            {
                sources++;
                var gm = GameMakerDataWinInspector.TryInspectDataFile(dataWin, extractSymbols: true);
                if (gm != null)
                {
                    foreach (var s in gm.GameplaySymbols)
                        if (s.Name.Contains(q, StringComparison.OrdinalIgnoreCase) && ScopeAllows(sc, s.Kind))
                            Emit(new StaticSymbolMatch(s.Name, s.Kind, "GameMaker", $"data.win:{s.SourceChunk}"));
                }
                if (ScopeAllows(sc, "type"))
                {
                    foreach (string obj in GameMakerDataWinInspector.TryReadObjectNames(dataWin, 2048))
                        if (obj.Contains(q, StringComparison.OrdinalIgnoreCase))
                            Emit(new StaticSymbolMatch(obj, "Object", "GameMaker", "data.win:OBJT"));
                }
                if (ScopeAllows(sc, "method"))
                {
                    foreach (var scpt in GameMakerDataWinInspector.TryReadScriptAndCodeNames(dataWin, 1024))
                        if (scpt.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                            Emit(new StaticSymbolMatch(scpt.Name, scpt.Kind, "GameMaker", $"data.win:{scpt.SourceChunk}"));
                }
            }

            // 2. Unity Mono / .NET ECMA-335 assemblies
            foreach (string dll in DiscoverManagedGameAssemblies(gameRoot, executablePath))
            {
                ct.ThrowIfCancellationRequested();
                if (matches.Count >= maxResults) { truncated = true; break; }
                sources++;
                SearchEcma335Assembly(dll, q, sc, Emit, () => matches.Count >= maxResults);
            }

            // 3. Unity IL2CPP global-metadata.dat (fast bounded string table scan when unencrypted)
            string? unityData = BinaryProtectionInspector.FindUnityDataDirectory(gameRoot, executablePath);
            if (unityData != null && matches.Count < maxResults)
            {
                string metaPath = Path.Combine(unityData, "il2cpp_data", "Metadata", "global-metadata.dat");
                if (File.Exists(metaPath) && (File.GetAttributes(metaPath) & FileAttributes.ReparsePoint) == 0)
                {
                    sources++;
                    SearchIl2CppMetadataStrings(metaPath, q, Emit, () => matches.Count >= maxResults);
                }
            }

            // 4. Native PE RTTI (MSVC + Itanium) & Exports
            if (File.Exists(executablePath) && matches.Count < maxResults && (sc is "all" or "rtti" or "types" or "methods"))
            {
                sources++;
                var pe = PeStaticReconInspector.InspectBinary(executablePath, ct);
                if (sc is "all" or "rtti" or "types")
                {
                    foreach (string cls in pe.MsvcRttiClasses)
                        if (cls.Contains(q, StringComparison.OrdinalIgnoreCase))
                            Emit(new StaticSymbolMatch(cls, "MsvcRttiClass", pe.ModuleName, "pe:msvc_rtti"));
                    foreach (string cls in pe.ItaniumRttiClasses)
                        if (cls.Contains(q, StringComparison.OrdinalIgnoreCase))
                            Emit(new StaticSymbolMatch(cls, "ItaniumRttiClass", pe.ModuleName, "pe:itanium_rtti"));
                }
                if (sc is "all" or "methods")
                {
                    foreach (string exp in pe.ExportedSymbols)
                        if (exp.Contains(q, StringComparison.OrdinalIgnoreCase))
                            Emit(new StaticSymbolMatch(exp, "Export", pe.ModuleName, "pe:export"));
                }
            }

            // 5. Loose Unreal .uasset/.umap NameMap & Godot RSRC .res/.scn string tables (bounded read-only scan)
            if (matches.Count < maxResults && sc is "all" or "types" or "fields" or "strings")
            {
                SearchLooseEngineBinarySymbols(gameRoot, q, Emit, () => matches.Count >= maxResults, ref sources, ct);
            }

            // 6. In-memory packed engine binary symbols inside Godot .pck, Unreal .pak, and RPG Maker .rgss* archives (zero disk extraction)
            if (matches.Count < maxResults && sc is "all" or "types" or "fields" or "strings")
            {
                SearchPackedEngineBinarySymbols(gameRoot, q, Emit, () => matches.Count >= maxResults, ref sources, ct);
            }

            return new StaticSymbolSearchResult(q, sc, sources, matches, truncated);
        }, ct);
    }

    public Task<BinaryStructureSummary> InspectBinaryStructureAsync(
        string executablePath,
        string? moduleFileName = null,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string? target = ResolveTargetBinaryInGameRoot(executablePath, moduleFileName);
            if (target == null)
                return new BinaryStructureSummary(moduleFileName ?? Path.GetFileName(executablePath ?? ""), "Unknown", 0, "Unknown", null, [], [], [], [], [], [], [], [], [], [],
                    "目标模块不存在或不在当前游戏目录内。");
            return PeStaticReconInspector.InspectBinary(target, ct);
        }, ct);
    }

    public Task<StringXrefResult> FindStringCodeXrefsAsync(
        string executablePath,
        string stringQuery,
        string? moduleFileName = null,
        int maxHits = 5,
        CancellationToken ct = default)
    {
        return Task.Run(() =>
        {
            string? target = ResolveTargetBinaryInGameRoot(executablePath, moduleFileName);
            if (target == null)
                return new StringXrefResult(moduleFileName ?? "", stringQuery ?? "", 0, [], false, 0,
                    "目标模块不存在或超出当前游戏根目录。");
            return PeStaticReconInspector.FindStringCodeXrefs(target, stringQuery, maxHits, contextRadius: 8, ct);
        }, ct);
    }

    /// <summary>
    /// Detects standard IEEE CRC32 or Adler32 checksums at head/tail of a save file (or flags suspected
    /// fixed-width checksum blocks when comparing two same-length saves).
    /// </summary>
    public static SaveChecksumDiagnostic InspectSaveChecksumFile(string primaryPath, string? peerPath = null) =>
        InspectSaveChecksumFileWithPeerStatus(primaryPath, peerPath, out _);

    public static SaveChecksumDiagnostic InspectSaveChecksumFileWithPeerStatus(
        string primaryPath, string? peerPath, out bool peerLoaded) =>
        InspectSaveChecksumFileWithPeerStatus(primaryPath, peerPath, out peerLoaded, CancellationToken.None);

    public static SaveChecksumDiagnostic InspectSaveChecksumFileWithPeerStatus(
        string primaryPath, string? peerPath, out bool peerLoaded, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        peerLoaded = false;
        const long MaxSaveInspectBytes = 16L * 1024 * 1024;
        if (string.IsNullOrWhiteSpace(primaryPath))
            return new SaveChecksumDiagnostic(false, "None", null, "存档文件不存在。");
        string normPrimary;
        try
        {
            normPrimary = SavePaths.Normalize(primaryPath);
            SavePaths.CheckLinks(normPrimary);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new SaveChecksumDiagnostic(false, "None", null, $"存档路径未通过安全核验：{ex.Message}");
        }
        if (!File.Exists(normPrimary))
            return new SaveChecksumDiagnostic(false, "None", null, "存档文件不存在。");
        var pfi = new FileInfo(normPrimary);
        if (pfi.Length < 12 || pfi.Length > MaxSaveInspectBytes)
            return new SaveChecksumDiagnostic(false, "None", null, $"存档大小超出校验和静态检查范围（{pfi.Length} B）。");
        byte[] primary = ReadBoundedBytes(normPrimary, (int)pfi.Length, cancellationToken);
        byte[]? peer = null;
        if (!string.IsNullOrWhiteSpace(peerPath))
        {
            try
            {
                string normPeer = SavePaths.Normalize(peerPath);
                SavePaths.CheckLinks(normPeer);
                if (!string.Equals(normPeer, normPrimary, StringComparison.OrdinalIgnoreCase) && File.Exists(normPeer))
                {
                    var sfi = new FileInfo(normPeer);
                    if (sfi.Length >= 12 && sfi.Length <= MaxSaveInspectBytes)
                    {
                        byte[] candidate = ReadBoundedBytes(normPeer, (int)sfi.Length, cancellationToken);
                        if (candidate.Length >= 12)
                        {
                            peer = candidate;
                            peerLoaded = true;
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var result = InspectSaveChecksum(primary, peer);
        cancellationToken.ThrowIfCancellationRequested();
        return result;
    }

    static byte[] ReadBoundedBytes(string path, int len, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] buf = new byte[len];
        int total = 0;
        while (total < len)
        {
            cancellationToken.ThrowIfCancellationRequested();
            int n = fs.Read(buf, total, Math.Min(64 * 1024, len - total));
            if (n <= 0) break;
            total += n;
        }
        return total == len ? buf : buf[..total];
    }

    public static SaveChecksumDiagnostic InspectSaveChecksum(byte[] saveBytes, byte[]? peerSaveBytes = null)
    {
        if (saveBytes.Length < 12)
            return new SaveChecksumDiagnostic(false, "None", null, "存档过短，未检出校验和。");

        // Primary path: unified SaveChecksumPatcher covers CRC32, CRC32C, Adler32 (head/tail/header+4/+8/+12), MD5 (16B), SHA256 (32B)
        if (SaveChecksumPatcher.TryDetectUnambiguous(saveBytes, out var verified) && verified != null)
        {
            return new SaveChecksumDiagnostic(true, verified.Algorithm, verified.ChecksumOffset,
                $"检出 {verified.Summary}，修改后将自动重算校验和。");
        }

        // Short-save (12..15B) fallback for standard 4-byte CRC32 / Adler32 at tail or head
        uint crcTailBody = ComputeCrc32(saveBytes.AsSpan(0, saveBytes.Length - 4));
        uint tailLe = BinaryPrimitives.ReadUInt32LittleEndian(saveBytes.AsSpan(saveBytes.Length - 4, 4));
        uint tailBe = BinaryPrimitives.ReadUInt32BigEndian(saveBytes.AsSpan(saveBytes.Length - 4, 4));
        if (crcTailBody == tailLe || crcTailBody == tailBe)
            return new SaveChecksumDiagnostic(true, "CRC32", saveBytes.Length - 4,
                $"存档末尾 +0x{saveBytes.Length - 4:X} 检出标准 CRC32 校验和（{(crcTailBody == tailLe ? "小端" : "大端")}），直接改字节须重算校验和。");

        uint crcHeadBody = ComputeCrc32(saveBytes.AsSpan(4));
        uint headLe = BinaryPrimitives.ReadUInt32LittleEndian(saveBytes.AsSpan(0, 4));
        uint headBe = BinaryPrimitives.ReadUInt32BigEndian(saveBytes.AsSpan(0, 4));
        if (crcHeadBody == headLe || crcHeadBody == headBe)
            return new SaveChecksumDiagnostic(true, "CRC32", 0,
                $"存档头部 +0x0 检出标准 CRC32 校验和（{(crcHeadBody == headLe ? "小端" : "大端")}），直接改字节须重算校验和。");

        uint adlerTail = ComputeAdler32(saveBytes.AsSpan(0, saveBytes.Length - 4));
        if (adlerTail == tailLe || adlerTail == tailBe)
            return new SaveChecksumDiagnostic(true, "Adler32", saveBytes.Length - 4,
                $"存档末尾 +0x{saveBytes.Length - 4:X} 检出标准 Adler32 校验和（{(adlerTail == tailLe ? "小端" : "大端")}），直接改字节须重算校验和。");

        uint adlerHead = ComputeAdler32(saveBytes.AsSpan(4));
        if (adlerHead == headLe || adlerHead == headBe)
            return new SaveChecksumDiagnostic(true, "Adler32", 0,
                $"存档头部 +0x0 检出标准 Adler32 校验和（{(adlerHead == headLe ? "小端" : "大端")}），直接改字节须重算校验和。");

        // Heuristic on peer comparison: if header/footer 4..32B changed completely alongside a tiny localized body edit
        if (peerSaveBytes != null && peerSaveBytes.Length == saveBytes.Length && saveBytes.Length >= 64)
        {
            int bodyDiffs = 0;
            for (int i = 16; i < saveBytes.Length - 16; i++)
                if (saveBytes[i] != peerSaveBytes[i]) bodyDiffs++;
            int headDiffs = 0;
            for (int i = 0; i < 4; i++) if (saveBytes[i] != peerSaveBytes[i]) headDiffs++;
            int tailDiffs = 0;
            for (int i = saveBytes.Length - 4; i < saveBytes.Length; i++) if (saveBytes[i] != peerSaveBytes[i]) tailDiffs++;

            if (bodyDiffs is > 0 and <= 16 && (headDiffs == 4 || tailDiffs == 4))
            {
                int off = tailDiffs == 4 ? saveBytes.Length - 4 : 0;
                return new SaveChecksumDiagnostic(true, "SuspectedCustomChecksum", off,
                    $"双档对比发现正文仅改动 {bodyDiffs}B 时 {(off == 0 ? "头部 +0x0" : $"末尾 +0x{off:X}")} 4B 整体跳变，疑似自定义校验和；若改档报错请优先走内存修改。");
            }
        }

        return new SaveChecksumDiagnostic(false, "None", null, "未检出标准头部/尾部 CRC32 或 Adler32 校验和。");
    }

    static int ReadUnrealMajor(string root)
    {
        string file = Path.Combine(root, "Engine", "Build", "Build.version");
        try
        {
            if (!File.Exists(file)) return 0;
            SavePaths.CheckLinks(file);
            using var stream = File.OpenRead(file);
            if (stream.Length is < 2 or > 16384) return 0;
            byte[] data = new byte[stream.Length];
            stream.ReadExactly(data);
            string json = data.AsSpan().StartsWith(new byte[] { 0xff, 0xfe })
                ? new UnicodeEncoding(false, false, true).GetString(data, 2, data.Length - 2)
                : new UTF8Encoding(false, true).GetString(data).TrimStart('\ufeff');
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowDuplicateProperties = false });
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("MajorVersion", out var major)
                && major.ValueKind == JsonValueKind.Number && major.TryGetInt32(out int value) && value is 4 or 5 ? value : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or JsonException or InvalidDataException)
        { return 0; }
    }

    static int ReadGodotMajor(string exe)
    {
        string file = Path.ChangeExtension(exe, ".pck");
        try
        {
            if (!File.Exists(file)) return 0;
            SavePaths.CheckLinks(file);
            using var input = File.OpenRead(file);
            if (input.Length < 20) return 0;
            Span<byte> header = stackalloc byte[20];
            input.ReadExactly(header);
            int version = BinaryPrimitives.ReadInt32LittleEndian(header[4..]);
            int major = BinaryPrimitives.ReadInt32LittleEndian(header[8..]);
            return header[..4].SequenceEqual("GDPC"u8) && (version, major) is (1, 3) or (2 or 3, 4) ? major : 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
        { return 0; }
    }

    static (string EngineFamily, string SubEngine, List<string> EmbeddedVms) ClassifyEngineAndVms(
        string exePath,
        string gameRoot,
        BinaryStructureSummary peInfo,
        List<string> activeProviders)
    {
        var vms = new HashSet<string>(peInfo.EmbeddedVmMarkers, StringComparer.OrdinalIgnoreCase);
        foreach (string imp in peInfo.ScriptVmImports)
        {
            string low = imp.ToLowerInvariant();
            if (low.StartsWith("lua", StringComparison.Ordinal)) vms.Add(low.Contains("51") ? "Lua 5.1 / LuaJIT" : "Lua");
            else if (low.StartsWith("python", StringComparison.Ordinal)) vms.Add("CPython");
            else if (low is "nw.dll" or "node.dll" or "libcef.dll" or "v8.dll") vms.Add("V8 / JS");
            else if (low == "libhl.dll") vms.Add("HashLink");
            else if (low == "jvm.dll") vms.Add("JVM");
        }

        // Check sibling DLLs in executable directory for dynamically loaded VMs/engines
        string exeDir = Path.GetDirectoryName(exePath) ?? gameRoot;
        var siblingDlls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (string f in Directory.EnumerateFiles(exeDir, "*.dll").Order(StringComparer.OrdinalIgnoreCase).Take(128))
                siblingDlls.Add(Path.GetFileName(f));
        }
        catch { }

        if (siblingDlls.Any(d => d.StartsWith("lua", StringComparison.OrdinalIgnoreCase))) vms.Add("Lua");
        if (siblingDlls.Contains("libhl.dll")) vms.Add("HashLink");
        if (siblingDlls.Contains("nw.dll") || siblingDlls.Contains("libcef.dll")) vms.Add("V8 / JS");
        if (siblingDlls.Contains("jvm.dll")) vms.Add("JVM");

        string exeLow = Path.GetFileName(exePath).ToLowerInvariant();
        if (exeLow is "pcsx2.exe" or "pcsx2-qt.exe" or "rpcs3.exe" or "ryujinx.exe" or "yuzu.exe" or "dolphin.exe"
            or "retroarch.exe" or "duckstation-qt-x64-releaseltcg.exe" or "cemu.exe" or "xenia.exe" or "dosbox.exe")
            return ("emulator", Path.GetFileNameWithoutExtension(exeLow), vms.ToList());

        // GameMaker
        var gm = GameMakerDataWinInspector.TryInspect(exePath, extractSymbols: false);
        if (gm != null)
            return ("gamemaker", $"{gm.RuntimeKind.ToLowerInvariant()}_bc{gm.BytecodeVersion}", vms.ToList());

        // Unity
        string? unityData = BinaryProtectionInspector.FindUnityDataDirectory(gameRoot, exePath);
        if (unityData != null || siblingDlls.Contains("UnityPlayer.dll") || siblingDlls.Contains("GameAssembly.dll"))
        {
            if (siblingDlls.Contains("GameAssembly.dll") || (unityData != null && File.Exists(Path.Combine(unityData, "il2cpp_data", "Metadata", "global-metadata.dat"))))
                return ("unity_il2cpp", "il2cpp", vms.ToList());
            if (siblingDlls.Contains("mono-2.0-bdwgc.dll") || siblingDlls.Contains("mono.dll") || (unityData != null && Directory.Exists(Path.Combine(unityData, "Managed"))))
                return ("unity_mono", "mono", vms.ToList());
            return ("unity", "", vms.ToList());
        }

        // Unreal
        if (exeLow.Contains("-shipping", StringComparison.Ordinal) || activeProviders.Contains("builtin.unreal.pak")
            || UnrealPakGamePackProvider.HasIoStoreArchives(gameRoot))
        {
            string sub = ReadUnrealMajor(gameRoot) switch
            {
                4 => "ue4", 5 => "ue5",
                _ => UnrealPakGamePackProvider.HasIoStoreArchives(gameRoot) ? "ue5_or_ue4_iostore" : "unreal"
            };
            return ("unreal", sub, vms.ToList());
        }

        // Godot
        int godot = ReadGodotMajor(exePath);
        if (godot != 0 || siblingDlls.Contains("GodotSharp.dll") ||
            activeProviders.Contains("builtin.godot.pck") && !SafeHasMatchingFile(exeDir, "*.pck"))
        {
            bool isDotNet = siblingDlls.Contains("GodotSharp.dll") || SafeHasMatchingDirectory(gameRoot, "data_*");
            string generation = godot == 0 ? "godot" : "godot" + godot;
            return ("godot", generation + (isDotNet ? "_dotnet" : ""), vms.ToList());
        }

        // RPG Maker
        if (activeProviders.Contains("builtin.rpgmaker") || siblingDlls.Any(d => d.StartsWith("RGSS", StringComparison.OrdinalIgnoreCase)))
        {
            bool isOldRgss = siblingDlls.Any(d => d.StartsWith("RGSS", StringComparison.OrdinalIgnoreCase))
                || SafeHasMatchingFile(gameRoot, "*.rgss*");
            bool mv = File.Exists(Path.Combine(gameRoot, "www", "js", "rpg_core.js"));
            bool mz = File.Exists(Path.Combine(gameRoot, "js", "rmmz_core.js"));
            string variant = mv == mz ? "mv_mz_js" : mv ? "mv_js" : "mz_js";
            return ("rpgmaker", isOldRgss ? "rgss_ruby" : variant, vms.ToList());
        }

        // Ren'Py
        if (activeProviders.Contains("builtin.renpy.rpa") || Directory.Exists(Path.Combine(gameRoot, "renpy")))
            return ("renpy", "python_renpy", vms.ToList());

        // MonoGame / FNA / .NET
        if (siblingDlls.Contains("MonoGame.Framework.dll") || siblingDlls.Contains("FNA.dll")
            || siblingDlls.Any(d => d.StartsWith("Microsoft.Xna.Framework", StringComparison.OrdinalIgnoreCase)))
            return ("monogame", "xna_fna", vms.ToList());
        if (siblingDlls.Contains("coreclr.dll") || siblingDlls.Contains("clr.dll")
            || SafeHasMatchingFile(exeDir, "*.runtimeconfig.json"))
            return ("dotnet_clr", "dotnet", vms.ToList());

        // Electron / NW.js
        if (activeProviders.Contains("builtin.electron.asar") || siblingDlls.Contains("nw.dll"))
            return ("custom_native", "electron_nwjs", vms.ToList());

        // Source / Source 2
        if (activeProviders.Contains("builtin.valve.vpk") || siblingDlls.Contains("tier0.dll") || siblingDlls.Contains("schemasystem.dll"))
            return ("source", siblingDlls.Contains("schemasystem.dll") ? "source2" : "source", vms.ToList());

        // Paradox Clausewitz (common/defines + paradox exe or BraceKV directory structure)
        if (Directory.Exists(Path.Combine(gameRoot, "common", "defines")))
            return ("custom_native", "clausewitz", vms.ToList());

        // CryEngine / Chrome / Love2D / Flash / HashLink / Creation / RE / Frostbite
        if (siblingDlls.Contains("CrySystem.dll") || siblingDlls.Contains("WHGame.dll"))
            return ("cryengine", "", vms.ToList());
        if (siblingDlls.Contains("love.dll"))
            return ("custom_native", "love2d", vms.ToList());
        if (siblingDlls.Contains("Adobe AIR.dll") || siblingDlls.Any(d => d.StartsWith("npswf", StringComparison.OrdinalIgnoreCase)))
            return ("custom_native", "adobe_flash", vms.ToList());
        if (siblingDlls.Contains("libhl.dll") || File.Exists(Path.Combine(gameRoot, "hlboot.dat")))
            return ("custom_native", "heaps_hashlink", vms.ToList());
        if (File.Exists(Path.Combine(gameRoot, "re_chunk_000.pak")))
            return ("re_engine", "", vms.ToList());
        string dataSub = Path.Combine(gameRoot, "Data");
        if (Directory.Exists(dataSub) && (SafeHasMatchingFile(dataSub, "*.bsa") || SafeHasMatchingFile(dataSub, "*.ba2")))
            return ("creation", "", vms.ToList());

        if (peInfo.Sections.Count == 0) return ("unknown", "", vms.ToList());
        return ("custom_native", peInfo.CompilerHint, vms.ToList());
    }

    static List<NumericEncodingHint> SynthesizeNumericHints(
        string engineFamily,
        string subEngine,
        List<string> embeddedVms,
        IReadOnlyList<ProtectionFinding> protections)
    {
        var hints = new List<NumericEncodingHint>();

        if (engineFamily == "gamemaker")
            hints.Add(new("Float64", "GameMaker GML 标量统一以 RValue(Float64) 存储，搜值请默认选 Float64。"));
        else if (engineFamily == "godot" && !subEngine.Contains("dotnet", StringComparison.OrdinalIgnoreCase))
            hints.Add(new("Float64", "Godot GDScript Variant 浮点为 Float64、整型为 Int64。"));
        else if (engineFamily == "unreal")
        {
            hints.Add(new("Float32", "Unreal 生命/耐力/倍率多为 Float32；若遇 GAS 属性请留意 BaseValue 与 CurrentValue 成对存储。"));
            if (subEngine.Contains("ue5", StringComparison.OrdinalIgnoreCase))
                hints.Add(new("Float64", "UE5 LWC 坐标与部分浮点已升级为 Float64。"));
        }
        else if (engineFamily == "rpgmaker")
        {
            if (subEngine == "rgss_ruby")
                hints.Add(new("ShiftedInt", "RPG Maker XP/VX/VXA 使用 Ruby Fixnum 编码（内存值 = 2*N + 1），搜整数前请乘 2 加 1 或直接改存档。", 2.0));
            else
                hints.Add(new("Float64", "RPG Maker MV/MZ 运行于 V8/NW.js（SMI 为 2*N 或 Float64），推荐直接改存档（.rpgsave/.rmmzsave）。", 2.0));
        }
        else if (subEngine == "clausewitz")
            hints.Add(new("ScaledInt", "Paradox Clausewitz 引擎资源/金钱常按 ×1000 定点数（Int32/Int64）存储，例如 100 金币内存常为 100000。", 1000.0));
        else if (subEngine == "adobe_flash")
            hints.Add(new("ShiftedInt", "Flash / Adobe AIR (AS3) 整型常左移 3 位（×8 编码），直接搜原值可能失败。", 8.0));
        else if (subEngine is "love2d" || embeddedVms.Any(v => v.Contains("LuaJIT", StringComparison.OrdinalIgnoreCase)))
            hints.Add(new("Float64", "LuaJIT / Love2D 全部数值以 IEEE-754 Float64 存储，类 CE 请优先选 Float64。"));
        else if (subEngine == "electron_nwjs" || embeddedVms.Any(v => v.Contains("V8", StringComparison.OrdinalIgnoreCase)))
            hints.Add(new("Float64", "Electron / NW.js (V8) 数值为 Float64 或 ×2 移位 SMI，建议优先检查 app.asar 配置表或存档。", 2.0));
        else if (engineFamily == "emulator")
            hints.Add(new("BigEndianOrGuestMap", "模拟器客机内存存在基址重映射；PS3/Wii/GC/Xbox360/WiiU 客机数据多为大端序（Big-Endian）。"));
        else if (engineFamily == "creation")
            hints.Add(new("Float32", "Bethesda Creation Engine ActorValue 属性以 Float32 为主，且分 Base/Mod/Current 三层。"));

        if (protections.Any(p => p.Category == "ValueEncryption"))
            hints.Add(new("Obscured", "检测到数值异或加密组件（ACTk ObscuredInt/Float），明文不常驻内存，建议优先查未加密字段、DR0 写点或改存档。"));

        return hints;
    }

    static List<string> SynthesizeRecommendedRoutes(
        string engineFamily,
        IReadOnlyList<ProtectionFinding> protections,
        List<string> activeProviders,
        HashSet<string> dataTableFormats,
        HashSet<string> saveFormats)
    {
        var routes = new List<string>();
        bool strongAc = protections.Any(p => p.Category == "AntiCheat" && p.Severity == ProtectionSeverity.StrongBarrier);

        if (engineFamily is "unity_mono" or "unity_il2cpp" or "unreal" or "godot" or "gamemaker" or "monogame" or "dotnet_clr" && !strongAc)
            routes.Add("EngineReflection");

        if (engineFamily is "rpgmaker" or "renpy" || saveFormats.Count > 0)
            routes.Add("SaveEdit");

        if (!strongAc)
        {
            routes.Add("CeScan");
            routes.Add("Dr0CodePatch");
        }

        if (activeProviders.Count > 0 || dataTableFormats.Count > 0)
            routes.Add("DataTableInspect");

        if (routes.Count == 0) routes.Add("SaveEdit");
        return routes.Distinct().ToList();
    }

    static List<string> SynthesizeLimitations(
        string engineFamily,
        IReadOnlyList<ProtectionFinding> protections,
        BinaryStructureSummary peInfo)
    {
        var limits = new List<string>();
        if (!string.IsNullOrWhiteSpace(peInfo.LimitationNote))
            limits.Add(peInfo.LimitationNote);
        foreach (var p in protections.Where(x => x.Severity == ProtectionSeverity.StrongBarrier))
            limits.Add($"{p.Product}：{p.ImpactOnTtc}");
        if (engineFamily == "emulator")
            limits.Add("模拟器进程与 PC 引擎先验库严格隔离，不套用 PC 游戏结构先验。");
        limits.Add("静态侦察全部为只读零执行；最终读写与锁定均须经实机回读验证与用户显式确认。");
        return limits;
    }

    static IEnumerable<string> DiscoverManagedGameAssemblies(string gameRoot, string executablePath)
    {
        var found = new List<string>();
        string? unityData = BinaryProtectionInspector.FindUnityDataDirectory(gameRoot, executablePath);
        if (unityData != null)
        {
            string managed = Path.Combine(unityData, "Managed");
            if (Directory.Exists(managed) && (File.GetAttributes(managed) & FileAttributes.ReparsePoint) == 0)
            {
                string primary = Path.Combine(managed, "Assembly-CSharp.dll");
                if (File.Exists(primary)) found.Add(primary);
                string firstPass = Path.Combine(managed, "Assembly-CSharp-firstpass.dll");
                if (File.Exists(firstPass)) found.Add(firstPass);
            }
        }
        // Also check sibling non-framework .NET DLLs (e.g., Godot 4 .NET / MonoGame)
        string? exeDir = Path.GetDirectoryName(executablePath);
        string exeStem = Path.GetFileNameWithoutExtension(executablePath);
        if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
        {
            string mainDll = Path.Combine(exeDir, exeStem + ".dll");
            if (File.Exists(mainDll) && !found.Contains(mainDll, StringComparer.OrdinalIgnoreCase))
                found.Add(mainDll);
        }
        return found.Take(4);
    }

    static void SearchEcma335Assembly(
        string dllPath,
        string query,
        string scope,
        Action<StaticSymbolMatch> emit,
        Func<bool> isFull)
    {
        try
        {
            var info = new FileInfo(dllPath);
            if (!info.Exists || info.Length < 512 || info.Length > 32L * 1024 * 1024) return;
            if ((File.GetAttributes(dllPath) & FileAttributes.ReparsePoint) != 0) return;
            using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return;
            var md = pe.GetMetadataReader();
            string src = "ecma335:" + Path.GetFileName(dllPath);

            foreach (var tdHandle in md.TypeDefinitions)
            {
                if (isFull()) return;
                var td = md.GetTypeDefinition(tdHandle);
                string ns = md.GetString(td.Namespace);
                string tName = md.GetString(td.Name);
                if (string.IsNullOrEmpty(tName) || tName == "<Module>" || tName.StartsWith('<')) continue;
                if (ns.StartsWith("System", StringComparison.Ordinal) || ns.StartsWith("Microsoft", StringComparison.Ordinal))
                    continue;
                string fullType = string.IsNullOrEmpty(ns) ? tName : $"{ns}.{tName}";

                if (ScopeAllows(scope, "type") && fullType.Contains(query, StringComparison.OrdinalIgnoreCase))
                    emit(new StaticSymbolMatch(fullType, "Type", ns, src));

                if (ScopeAllows(scope, "field"))
                {
                    foreach (var fh in td.GetFields())
                    {
                        if (isFull()) return;
                        string fn = md.GetString(md.GetFieldDefinition(fh).Name);
                        if (fn.Contains(query, StringComparison.OrdinalIgnoreCase))
                            emit(new StaticSymbolMatch(fn, "Field", fullType, src));
                    }
                }
                if (ScopeAllows(scope, "method"))
                {
                    foreach (var mh in td.GetMethods())
                    {
                        if (isFull()) return;
                        string mn = md.GetString(md.GetMethodDefinition(mh).Name);
                        if (!mn.StartsWith('.') && mn.Contains(query, StringComparison.OrdinalIgnoreCase))
                            emit(new StaticSymbolMatch(mn, "Method", fullType, src));
                    }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException) { }
    }

    static void SearchLooseEngineBinarySymbols(
        string gameRoot,
        string query,
        Action<StaticSymbolMatch> emit,
        Func<bool> isFull,
        ref int sources,
        CancellationToken ct)
    {
        const int MaxFilesToInspect = 24;
        int inspected = 0;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameRoot, 0));

        while (queue.TryDequeue(out var cur) && inspected < MaxFilesToInspect && !isFull())
        {
            ct.ThrowIfCancellationRequested();
            IEnumerable<string> entries;
            try { entries = Directory.EnumerateFileSystemEntries(cur.Dir); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }

            foreach (string entry in entries)
            {
                ct.ThrowIfCancellationRequested();
                if (inspected >= MaxFilesToInspect || isFull()) break;
                FileAttributes attr;
                try { attr = File.GetAttributes(entry); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
                if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    continue;

                string name = Path.GetFileName(entry);
                if ((attr & FileAttributes.Directory) != 0)
                {
                    if (cur.Depth < 4 && !name.StartsWith('.')
                        && !name.Equals("Saved", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("Logs", StringComparison.OrdinalIgnoreCase)
                        && !name.Equals("Engine", StringComparison.OrdinalIgnoreCase))
                        queue.Enqueue((entry, cur.Depth + 1));
                    continue;
                }

                string ext = Path.GetExtension(name);
                if (ext.Equals(".uasset", StringComparison.OrdinalIgnoreCase) || ext.Equals(".umap", StringComparison.OrdinalIgnoreCase))
                {
                    var hdr = UnrealUassetNameReader.TryInspectFile(entry, maxNames: 4096, ct);
                    if (hdr == null) continue;
                    inspected++;
                    sources++;
                    foreach (string sym in hdr.Names)
                    {
                        if (isFull()) break;
                        if (sym.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add($"ue:{sym}"))
                            emit(new StaticSymbolMatch(sym, "UnrealAssetName", name, $"uasset:{name}"));
                    }
                }
                else if (ext.Equals(".res", StringComparison.OrdinalIgnoreCase) || ext.Equals(".scn", StringComparison.OrdinalIgnoreCase))
                {
                    var rsrc = GodotRsrcStringReader.TryInspectFile(entry, maxStrings: 4096, ct);
                    if (rsrc == null) continue;
                    inspected++;
                    sources++;
                    foreach (string sym in rsrc.StringTable)
                    {
                        if (isFull()) break;
                        if (sym.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add($"gd:{sym}"))
                            emit(new StaticSymbolMatch(sym, "GodotRsrcString", name, $"rsrc:{name}"));
                    }
                }
            }
        }
    }

    static void SearchIl2CppMetadataStrings(string metaPath, string query, Action<StaticSymbolMatch> emit, Func<bool> isFull)
    {
        try
        {
            if ((File.GetAttributes(metaPath) & FileAttributes.ReparsePoint) != 0) return;
            using var fs = new FileStream(metaPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 256 || fs.Length > 64L * 1024 * 1024) return;
            Span<byte> hdr = stackalloc byte[32];
            if (fs.Read(hdr) != 32) return;
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]) != Il2CppMagic) return;
            int version = BinaryPrimitives.ReadInt32LittleEndian(hdr[4..8]);
            if (version is < 24 or > 35) return;

            // Section index 2 in global-metadata.dat header is `stringOffset` (offset 24) and `stringCount` (offset 28)
            int strOff = BinaryPrimitives.ReadInt32LittleEndian(hdr[24..28]);
            int strLen = BinaryPrimitives.ReadInt32LittleEndian(hdr[28..32]);
            if (strOff <= 0 || strLen <= 0 || (long)strOff + strLen > fs.Length) return;

            int readLen = Math.Min(strLen, 8 * 1024 * 1024);
            byte[] buf = new byte[readLen];
            fs.Position = strOff;
            int got = fs.Read(buf, 0, readLen);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            int start = 0;
            for (int i = 0; i < got && !isFull(); i++)
            {
                if (buf[i] != 0) continue;
                int len = i - start;
                if (len >= query.Length && len <= 128)
                {
                    string s = Encoding.UTF8.GetString(buf, start, len);
                    if (s.Contains(query, StringComparison.OrdinalIgnoreCase) && !s.Contains('\n') && seen.Add(s))
                        emit(new StaticSymbolMatch(s, "Il2CppSymbol", $"v{version}", "il2cpp:global-metadata.dat"));
                }
                start = i + 1;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    static bool ScopeAllows(string scope, string kind)
    {
        if (scope is "" or "all") return true;
        string k = kind.ToLowerInvariant();
        return scope switch
        {
            "types" or "type" => k.Contains("type") || k.Contains("object") || k.Contains("rtti"),
            "fields" or "field" => k.Contains("field") || k.Contains("var"),
            "methods" or "method" => k.Contains("method") || k.Contains("script") || k.Contains("code") || k.Contains("export"),
            "rtti" => k.Contains("rtti"),
            _ => true
        };
    }

    static string? ResolveSafeGameRoot(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return null;
        try
        {
            string norm = SavePaths.Normalize(executablePath);
            SavePaths.CheckLinks(norm);
            string? root = GamePackIndexer.ResolveGameRootFromExecutable(norm) ?? Path.GetDirectoryName(norm);
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) return null;
            SavePaths.CheckLinks(root);
            return root;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    static bool SafeHasMatchingFile(string directory, string pattern)
    {
        try { return Directory.EnumerateFiles(directory, pattern).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    static bool SafeHasMatchingDirectory(string directory, string pattern)
    {
        try { return Directory.EnumerateDirectories(directory, pattern).Any(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return false; }
    }

    static string? ResolveTargetBinaryInGameRoot(string? executablePath, string? moduleFileName)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath))
            return null;
        string normExe;
        try
        {
            normExe = SavePaths.Normalize(executablePath);
            SavePaths.CheckLinks(normExe);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
        if (string.IsNullOrWhiteSpace(moduleFileName)
            || moduleFileName.Equals(Path.GetFileName(normExe), StringComparison.OrdinalIgnoreCase))
        {
            return File.Exists(normExe) ? normExe : null;
        }
        if (moduleFileName.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(moduleFileName)
            || moduleFileName.Contains('/') || moduleFileName.Contains('\\')
            || moduleFileName.IndexOfAny([':', '\0']) >= 0)
            return null;

        string? exeDir = Path.GetDirectoryName(normExe);
        if (!string.IsNullOrEmpty(exeDir))
        {
            try
            {
                string sibling = SavePaths.Normalize(Path.Combine(exeDir, moduleFileName));
                if (File.Exists(sibling))
                {
                    SavePaths.CheckLinks(sibling);
                    return sibling;
                }
            }
            catch { }
        }
        string? root = GamePackIndexer.ResolveGameRootFromExecutable(normExe);
        if (!string.IsNullOrEmpty(root))
        {
            try
            {
                string inRoot = SavePaths.Normalize(Path.Combine(root, moduleFileName));
                if (File.Exists(inRoot))
                {
                    SavePaths.CheckLinks(inRoot);
                    return inRoot;
                }
            }
            catch { }
        }
        return null;
    }

    static string MakeRedactedRelativePath(string gameRoot, string fullPath)
    {
        string rel = Path.GetRelativePath(gameRoot, fullPath).Replace('\\', '/');
        return rel == "." ? "." : rel;
    }

    static bool IsPathInsideRoot(string root, string candidate)
    {
        string rel = Path.GetRelativePath(root, candidate);
        return rel == "." || (!Path.IsPathRooted(rel) && rel != ".."
            && !rel.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    static byte[] ReadBoundedBytes(Stream stream, int cap)
    {
        using var ms = new MemoryStream();
        byte[] chunk = new byte[Math.Min(16384, Math.Max(256, cap))];
        int remaining = cap;
        while (remaining > 0)
        {
            int n = stream.Read(chunk, 0, Math.Min(chunk.Length, remaining));
            if (n <= 0) break;
            ms.Write(chunk, 0, n);
            remaining -= n;
        }
        return ms.ToArray();
    }

    public Task<ManagedDecompileResult> DecompileManagedMethodAsync(
        string executablePath,
        string typeName,
        string? methodName = null,
        string? assemblyFileName = null,
        int maxChars = ManagedMethodDecompiler.DefaultMaxChars,
        CancellationToken ct = default)
    {
        return Task.Run(() => ManagedMethodDecompiler.Decompile(executablePath, typeName, methodName, assemblyFileName, maxChars, ct), ct);
    }

    public ManagedDecompileResult DecompileManagedMethod(
        string executablePath,
        string typeName,
        string? methodName = null,
        string? assemblyFileName = null,
        int maxChars = ManagedMethodDecompiler.DefaultMaxChars,
        CancellationToken ct = default) =>
        ManagedMethodDecompiler.Decompile(executablePath, typeName, methodName, assemblyFileName, maxChars, ct);

    public Task<WildcardAobResult> GenerateWildcardAobAsync(
        string executablePath,
        ulong targetRva,
        string? moduleFileName = null,
        int minBytes = 12,
        int maxBytes = 32,
        CancellationToken ct = default)
    {
        return Task.Run(() => GenerateWildcardAob(executablePath, targetRva, moduleFileName, minBytes, maxBytes, ct), ct);
    }

    public WildcardAobResult GenerateWildcardAob(
        string executablePath,
        ulong targetRva,
        string? moduleFileName = null,
        int minBytes = 12,
        int maxBytes = 32,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return new WildcardAobResult(false, moduleFileName ?? "", targetRva, "", 0, 0, false, null, null, [], "未提供有效游戏路径。");

        string? resolved = ResolveTargetBinaryInGameRoot(executablePath, moduleFileName);
        if (resolved == null)
            return new WildcardAobResult(false, moduleFileName ?? "", targetRva, "", 0, 0, false, null, null, [],
                $"未在 <GAME_ROOT> 下找到指定模块 '{moduleFileName}'。");

        return PeStaticReconInspector.GenerateWildcardAob(resolved, targetRva, minBytes, maxBytes, ct);
    }

    public Task<GameDictionaryLookupResult> LookupGameDictionaryAsync(
        string executablePath,
        string? query = null,
        string? category = null,
        int maxResults = 40,
        CancellationToken ct = default)
    {
        return Task.Run(() => LookupGameDictionary(executablePath, query, category, maxResults, ct), ct);
    }

    public GameDictionaryLookupResult LookupGameDictionary(
        string executablePath,
        string? query = null,
        string? category = null,
        int maxResults = 40,
        CancellationToken ct = default)
    {
        string q = (query ?? "").Trim();
        string cat = (category ?? "").Trim();
        maxResults = Math.Clamp(maxResults, 1, 80);

        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return new GameDictionaryLookupResult(q, cat, 0, [], false, "未提供有效游戏路径。");

        string normalizedExe;
        try
        {
            normalizedExe = SavePaths.Normalize(executablePath);
            SavePaths.CheckLinks(normalizedExe);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new GameDictionaryLookupResult(q, cat, 0, [], false, "目标路径不受支持（网络路径或符号链接/重解析点），已拒绝静态查表。");
        }
        string gameRoot = GamePackIndexer.ResolveGameRootFromExecutable(normalizedExe)
            ?? Path.GetDirectoryName(normalizedExe)!;

        var entries = new List<GameDictionaryEntry>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string entryCat, string keyOrId, string displayName, string sampleValue, string source)
        {
            if (cat.Length > 0 && !entryCat.Contains(cat, StringComparison.OrdinalIgnoreCase))
                return;
            if (q.Length > 0
                && !keyOrId.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !displayName.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !sampleValue.Contains(q, StringComparison.OrdinalIgnoreCase)
                && !source.Contains(q, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
            string dedupe = $"{entryCat}|{keyOrId}|{displayName}";
            if (!seen.Add(dedupe)) return;
            entries.Add(new GameDictionaryEntry(entryCat, keyOrId, displayName, sampleValue, source));
        }

        // 1. RPG Maker MV/MZ structured database tables (Items/Weapons/Armors/Actors/Skills/Enemies)
        string wwwDir = Path.Combine(gameRoot, "www");
        bool wwwSafe = Directory.Exists(wwwDir) && (File.GetAttributes(wwwDir) & FileAttributes.ReparsePoint) == 0;
        string[] rpgDataDirs = wwwSafe
            ? [Path.Combine(gameRoot, "data"), Path.Combine(wwwDir, "data")]
            : [Path.Combine(gameRoot, "data")];
        (string FileName, string CatName)[] rpgTables =
        [
            ("Items.json", "item"),
            ("Weapons.json", "weapon"),
            ("Armors.json", "armor"),
            ("Actors.json", "actor"),
            ("Skills.json", "skill"),
            ("Enemies.json", "enemy")
        ];
        foreach (string dataDir in rpgDataDirs)
        {
            if (!Directory.Exists(dataDir)) continue;
            try { if ((File.GetAttributes(dataDir) & FileAttributes.ReparsePoint) != 0) continue; } catch { continue; }
            foreach (var (fname, cname) in rpgTables)
            {
                ct.ThrowIfCancellationRequested();
                string full = Path.Combine(dataDir, fname);
                if (!File.Exists(full)) continue;
                try
                {
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0) continue;
                    var fi = new FileInfo(full);
                    if (fi.Length <= 0 || fi.Length > 4 * 1024 * 1024) continue;
                    string json = File.ReadAllText(full, Encoding.UTF8);
                    var idNames = RpgMakerGamePackProvider.TryExtractMvMzIdNames(json);
                    foreach (var kv in idNames)
                        TryAdd(cname, kv.Key.ToString(), kv.Value, "", $"data/{fname}");
                }
                catch { }
            }
        }

        // 1a. RPG Maker XP / VX / VX Ace binary Ruby Marshal 4.8 database tables (.rxdata / .rvdata / .rvdata2)
        string[] rgssDataDirs = [Path.Combine(gameRoot, "Data"), Path.Combine(gameRoot, "data")];
        (string Stem, string CatName)[] rgssTables =
        [
            ("Items", "item"),
            ("Weapons", "weapon"),
            ("Armors", "armor"),
            ("Actors", "actor"),
            ("Skills", "skill"),
            ("Enemies", "enemy")
        ];
        string[] rgssExts = [".rvdata2", ".rvdata", ".rxdata"];
        var seenRgssDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string dataDir in rgssDataDirs)
        {
            if (!Directory.Exists(dataDir) || !seenRgssDirs.Add(Path.GetFullPath(dataDir))) continue;
            if ((File.GetAttributes(dataDir) & FileAttributes.ReparsePoint) != 0) continue;
            foreach (var (stem, cname) in rgssTables)
            {
                foreach (string ext in rgssExts)
                {
                    ct.ThrowIfCancellationRequested();
                    string full = Path.Combine(dataDir, stem + ext);
                    if (!File.Exists(full)) continue;
                    try
                    {
                        var idNames = RpgMakerRubyMarshalReader.TryExtractIdNamesFromFile(full, maxItems: 2048, ct);
                        foreach (var kv in idNames)
                            TryAdd(cname, kv.Key.ToString(), kv.Value, "", $"Data/{stem}{ext}");
                    }
                    catch (OperationCanceledException) { throw; }
                    catch { }
                }
            }
        }

        // 1b. Unreal Engine .locres binary localization tables (loose files + inside unencrypted .pak archives)
        try
        {
            CollectUnrealLocresDictionaryEntries(gameRoot, TryAdd, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // 1c. FromSoftware .fmg binary localization tables (loose .fmg + inside .msgbnd/.msgbnd.dcx binders)
        try
        {
            CollectFromSoftFmgDictionaryEntries(gameRoot, TryAdd, ct);
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        // 2. General cross-engine GamePackIndex (Unity TextAssets, UE Pak, Bethesda BSA/BA2, Larian LSPK, Godot PCK, Valve VPK, Loose JSON/CSV/INI)
        try
        {
            var budget = new GamePackIndexBudget(MaxPacks: 8, MaxEntriesPerPack: 512, MaxParsedEntries: 120, MaxTimeMs: 1800);
            var idx = packIndexer.IndexGameDirectory(gameRoot, budget, ct);
            foreach (var kv in idx.ResourceIds)
                TryAdd("resource_id", kv.Key, kv.Value, "", "game_pack");
            foreach (var p in idx.FieldPriors)
                TryAdd(string.IsNullOrWhiteSpace(p.Category) ? "field" : p.Category, p.RawKey, p.DisplayHint ?? p.NormalizedKey, p.SampleValue, p.SampleSource);
            foreach (var t in idx.EntityTemplates)
            {
                string summary = t.NumericKeys.Count > 0 ? string.Join(", ", t.NumericKeys.Take(6)) : string.Join(", ", t.ResourceKeys.Take(6));
                TryAdd("template", t.TemplateId, t.TemplateId, summary, t.SourceEntry);
            }
        }
        catch (OperationCanceledException) { throw; }
        catch { }

        int total = entries.Count;
        bool truncated = total > maxResults;
        var sliced = entries.Take(maxResults).ToArray();
        string? note = total == 0 ? "未从游戏数据表或资源包中提取到匹配的词典条目。" : null;
        return new GameDictionaryLookupResult(q, cat, total, sliced, truncated, note);
    }

    public Task<StaticAnchorRelocationResult> RelocateStaticAnchorAsync(
        string executablePath,
        string? moduleFileName = null,
        string? oldAobPattern = null,
        string? anchorString = null,
        string? managedType = null,
        string? managedMethod = null,
        int maxCandidates = 5,
        CancellationToken ct = default)
    {
        return Task.Run(() => RelocateStaticAnchor(
            executablePath, moduleFileName, oldAobPattern, anchorString, managedType, managedMethod, maxCandidates, ct), ct);
    }

    public StaticAnchorRelocationResult RelocateStaticAnchor(
        string executablePath,
        string? moduleFileName = null,
        string? oldAobPattern = null,
        string? anchorString = null,
        string? managedType = null,
        string? managedMethod = null,
        int maxCandidates = 5,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || !File.Exists(executablePath))
            return new StaticAnchorRelocationResult(false, "none", moduleFileName ?? "", 0, [], 0, "未提供有效游戏路径。");

        string? resolved = ResolveTargetBinaryInGameRoot(executablePath, moduleFileName);
        if (resolved == null)
        {
            return new StaticAnchorRelocationResult(false, "none", moduleFileName ?? "", 0, [], 0,
                $"未在 <GAME_ROOT> 下找到指定模块 '{moduleFileName}'。");
        }

        return StaticAnchorRelocator.Relocate(
            executablePath, resolved, oldAobPattern, anchorString, managedType, managedMethod, maxCandidates, ct);
    }

    static void CollectUnrealLocresDictionaryEntries(
        string gameRoot,
        Action<string, string, string, string, string> tryAdd,
        CancellationToken ct)
    {
        int parsedFiles = 0;
        const int MaxLocresFiles = 6;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameRoot, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.TryDequeue(out var item) && parsedFiles < MaxLocresFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (parsedFiles >= MaxLocresFiles) break;
                    FileAttributes attr = File.GetAttributes(entry);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (item.Depth < 5 && !name.StartsWith('.')
                            && !name.Equals("Saved", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("Logs", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("Engine", StringComparison.OrdinalIgnoreCase))
                        {
                            queue.Enqueue((entry, item.Depth + 1));
                        }
                        continue;
                    }
                    if (!name.EndsWith(".locres", StringComparison.OrdinalIgnoreCase)) continue;
                    var parsed = UnrealLocresParser.ParseFile(entry, maxEntries: 1200, ct);
                    if (parsed.Count == 0) continue;
                    parsedFiles++;
                    string rel = MakeRedactedRelativePath(gameRoot, entry);
                    foreach (var le in parsed)
                    {
                        string keyId = string.IsNullOrEmpty(le.Namespace) ? le.Key : $"{le.Namespace}::{le.Key}";
                        tryAdd("localization", keyId, le.Value, "", rel);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        // Also scan .locres embedded inside unencrypted Unreal .pak archives
        if (parsedFiles < MaxLocresFiles)
        {
            var pakProvider = new UnrealPakGamePackProvider();
            var paks = pakProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4), ct);
            foreach (string pak in paks)
            {
                if (parsedFiles >= MaxLocresFiles) break;
                string relPak = MakeRedactedRelativePath(gameRoot, pak);
                UnrealPakGamePackProvider.CollectLocresEntries(pak, MaxLocresFiles - parsedFiles, 2 * 1024 * 1024, (entryPath, bytes) =>
                {
                    var parsed = UnrealLocresParser.Parse(bytes, maxEntries: 1200, ct);
                    if (parsed.Count == 0) return;
                    parsedFiles++;
                    foreach (var le in parsed)
                    {
                        string keyId = string.IsNullOrEmpty(le.Namespace) ? le.Key : $"{le.Namespace}::{le.Key}";
                        tryAdd("localization", keyId, le.Value, "", $"{relPak}!{entryPath}");
                    }
                }, ct);
            }
        }
    }

    static void CollectFromSoftFmgDictionaryEntries(
        string gameRoot,
        Action<string, string, string, string, string> tryAdd,
        CancellationToken ct)
    {
        int parsedFiles = 0;
        const int MaxFmgFiles = 12;
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((gameRoot, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        static string InferFmgCategory(string fileName)
        {
            string low = Path.GetFileNameWithoutExtension(fileName).ToLowerInvariant();
            if (low.Contains("weapon")) return "weapon";
            if (low.Contains("protector") || low.Contains("armor")) return "armor";
            if (low.Contains("goods") || low.Contains("item")) return "item";
            if (low.Contains("magic") || low.Contains("spell") || low.Contains("arts") || low.Contains("skill")) return "skill";
            if (low.Contains("accessory") || low.Contains("ring") || low.Contains("talisman")) return "accessory";
            if (low.Contains("npc")) return "npc";
            return "localization";
        }

        while (queue.TryDequeue(out var item) && parsedFiles < MaxFmgFiles)
        {
            ct.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    ct.ThrowIfCancellationRequested();
                    if (parsedFiles >= MaxFmgFiles) break;
                    FileAttributes attr = File.GetAttributes(entry);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (item.Depth < 4 && !name.StartsWith('.')
                            && !name.Equals("EasyAntiCheat", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("Saves", StringComparison.OrdinalIgnoreCase))
                        {
                            queue.Enqueue((entry, item.Depth + 1));
                        }
                        continue;
                    }
                    if (!name.EndsWith(".fmg", StringComparison.OrdinalIgnoreCase)) continue;
                    var parsed = FromSoftFmgParser.ParseFile(entry, maxEntries: 1000, ct);
                    if (parsed.Count == 0) continue;
                    parsedFiles++;
                    string rel = MakeRedactedRelativePath(gameRoot, entry);
                    string cat = InferFmgCategory(name);
                    foreach (var fe in parsed)
                        tryAdd(cat, fe.Id.ToString(), fe.Text, "", rel);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        if (parsedFiles < MaxFmgFiles)
        {
            var bndProvider = new FromSoftBndGamePackProvider();
            var binders = bndProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 6), ct);
            foreach (string binder in binders)
            {
                if (parsedFiles >= MaxFmgFiles) break;
                string relBinder = MakeRedactedRelativePath(gameRoot, binder);
                FromSoftBndGamePackProvider.CollectFmgEntries(binder, MaxFmgFiles - parsedFiles, 2 * 1024 * 1024, (entryPath, bytes) =>
                {
                    var parsed = FromSoftFmgParser.Parse(bytes, maxEntries: 1000, ct);
                    if (parsed.Count == 0) return;
                    parsedFiles++;
                    string cat = InferFmgCategory(entryPath);
                    foreach (var fe in parsed)
                        tryAdd(cat, fe.Id.ToString(), fe.Text, "", $"{relBinder}!{entryPath}");
                }, ct);
            }
        }
    }

    bool TryGetCached(CacheKey key, out BinaryStructureSummary report)
    {
        lock (cacheGate)
        {
            for (var node = capabilityCache.First; node != null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    capabilityCache.Remove(node);
                    capabilityCache.AddFirst(node);
                    report = node.Value.Report;
                    return true;
                }
            }
        }
        report = null!;
        return false;
    }

    void PutCached(CacheKey key, BinaryStructureSummary report)
    {
        lock (cacheGate)
        {
            for (var node = capabilityCache.First; node != null; node = node.Next)
            {
                if (node.Value.Key == key)
                {
                    capabilityCache.Remove(node);
                    break;
                }
            }
            capabilityCache.AddFirst((key, report));
            while (capabilityCache.Count > MaxCacheEntries)
                capabilityCache.RemoveLast();
        }
    }

    static void SearchPackedEngineBinarySymbols(
        string gameRoot,
        string query,
        Action<StaticSymbolMatch> emit,
        Func<bool> isFull,
        ref int sources,
        CancellationToken ct)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 6a. Packed Godot .pck / embedded-PCK .exe -> binary RSRC (.scn / .res) string tables
        if (!isFull())
        {
            var pckProvider = new GodotPckGamePackProvider();
            foreach (string pck in pckProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4), ct))
            {
                if (isFull()) break;
                string relPck = MakeRedactedRelativePath(gameRoot, pck);
                int localSources = 0;
                GodotPckGamePackProvider.CollectBinaryRsrcEntries(pck, maxFiles: 16, maxEntryBytes: GodotRsrcStringReader.MaxReadBytes, (entryPath, bytes) =>
                {
                    if (isFull()) return;
                    var info = GodotRsrcStringReader.TryParse(bytes);
                    if (info == null) return;
                    localSources++;
                    string src = $"{relPck}!{entryPath}";
                    foreach (string s in info.StringTable)
                    {
                        if (isFull()) break;
                        if (s.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("gd:" + s))
                            emit(new StaticSymbolMatch(s, "GodotRsrcString", info.ResourceType, src));
                    }
                }, ct);
                sources += localSources;
            }
        }

        // 6b. Packed unencrypted Unreal .pak -> .uasset / .umap NameMap symbols
        if (!isFull())
        {
            var pakProvider = new UnrealPakGamePackProvider();
            foreach (string pak in pakProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4), ct))
            {
                if (isFull()) break;
                string relPak = MakeRedactedRelativePath(gameRoot, pak);
                int localSources = 0;
                UnrealPakGamePackProvider.CollectUassetEntries(pak, query, maxFiles: 16, maxEntryBytes: UnrealUassetNameReader.MaxHeaderReadBytes, (entryPath, bytes) =>
                {
                    if (isFull()) return;
                    var info = UnrealUassetNameReader.TryParse(bytes);
                    if (info == null) return;
                    localSources++;
                    string src = $"{relPak}!{entryPath}";
                    foreach (string name in info.Names)
                    {
                        if (isFull()) break;
                        if (name.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("ue:" + name))
                            emit(new StaticSymbolMatch(name, "UnrealAssetName", $"UE{(info.FileVersionUE5 > 0 ? 5 : 4)}", src));
                    }
                }, ct);
                sources += localSources;
            }
        }

        // 6c. Packed RPG Maker .rgssad / .rgss2a / .rgss3a -> Ruby Marshal Data/*.{rxdata,rvdata,rvdata2} symbols
        if (!isFull())
        {
            var rpgProvider = new RpgMakerGamePackProvider();
            foreach (string srcPath in rpgProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 3), ct))
            {
                if (isFull()) break;
                if (!File.Exists(srcPath)) continue;
                string relArch = MakeRedactedRelativePath(gameRoot, srcPath);
                var entries = RpgMakerGamePackProvider.ListRgssEntries(srcPath, maxEntries: 4096);
                int parsedFiles = 0;
                foreach (var e in entries)
                {
                    if (isFull() || parsedFiles >= 12) break;
                    string norm = e.Path.Replace('\\', '/');
                    if (!norm.EndsWith(".rxdata", StringComparison.OrdinalIgnoreCase)
                        && !norm.EndsWith(".rvdata", StringComparison.OrdinalIgnoreCase)
                        && !norm.EndsWith(".rvdata2", StringComparison.OrdinalIgnoreCase))
                        continue;
                    byte[] raw = RpgMakerGamePackProvider.ReadRgssEntryBytes(srcPath, e, RpgMakerRubyMarshalReader.MaxFileBytes);
                    if (raw.Length < 4) continue;
                    var table = RpgMakerRubyMarshalReader.TryExtractIdNames(raw, maxItems: 1024, ct);
                    if (table.Count == 0) continue;
                    parsedFiles++;
                    sources++;
                    string src = $"{relArch}!{norm}";
                    foreach (var kv in table)
                    {
                        if (isFull()) break;
                        if (kv.Value.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("rgss:" + kv.Value))
                            emit(new StaticSymbolMatch(kv.Value, "RpgMakerMarshalSymbol", $"Id={kv.Key}", src));
                    }
                }
            }
        }

        // 6d. Packed Unity .assets / .bundle / .unity3d -> MonoScript (ClassID 115) & TextAsset (ClassID 49) symbols
        if (!isFull())
        {
            var unityProvider = new UnityAssetsGamePackProvider();
            var unityBudget = new GamePackIndexBudget(MaxPacks: 6, MaxEntriesPerPack: 1024, MaxEntryBytes: 256 * 1024);
            foreach (string srcPath in unityProvider.DiscoverSources(gameRoot, unityBudget, ct))
            {
                if (isFull()) break;
                string relPack = MakeRedactedRelativePath(gameRoot, srcPath);
                bool countedSource = false;
                unityProvider.CollectEntries(srcPath, unityBudget, (entry, openStream) =>
                {
                    if (isFull()) return false;
                    string norm = entry.EntryPath.Replace('\\', '/');
                    int monoIdx = norm.IndexOf("MonoScript/", StringComparison.OrdinalIgnoreCase);
                    if (monoIdx >= 0)
                    {
                        if (!countedSource) { countedSource = true; }
                        string tail = norm[(monoIdx + "MonoScript/".Length)..];
                        int slash = tail.IndexOf('/');
                        string asm = slash > 0 ? tail[..slash] : "Assembly";
                        string rest = slash > 0 ? tail[(slash + 1)..] : tail;
                        int at = rest.LastIndexOf('@');
                        string symName = at > 0 ? rest[..at] : Path.GetFileNameWithoutExtension(rest);
                        if (symName.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || asm.Contains(query, StringComparison.OrdinalIgnoreCase))
                        {
                            string fullSym = symName;
                            string asmName = asm;
                            try
                            {
                                using var st = openStream();
                                byte[] jsonBytes = ReadBoundedBytes(st, 8192);
                                using var doc = System.Text.Json.JsonDocument.Parse(jsonBytes);
                                var root = doc.RootElement;
                                string cn = root.TryGetProperty("class_name", out var cp) ? cp.GetString() ?? "" : "";
                                string ns = root.TryGetProperty("namespace", out var np) ? np.GetString() ?? "" : "";
                                string an = root.TryGetProperty("assembly_name", out var ap) ? ap.GetString() ?? "" : "";
                                if (!string.IsNullOrWhiteSpace(cn))
                                    fullSym = string.IsNullOrWhiteSpace(ns) ? cn : $"{ns}.{cn}";
                                if (!string.IsNullOrWhiteSpace(an))
                                    asmName = an;
                            }
                            catch { }
                            if (seen.Add("unity:ms:" + asmName + ":" + fullSym))
                                emit(new StaticSymbolMatch(fullSym, "UnityMonoScript", asmName, $"{relPack}!{norm}"));
                        }
                        return !isFull();
                    }
                    int txtIdx = norm.IndexOf("TextAsset/", StringComparison.OrdinalIgnoreCase);
                    if (txtIdx >= 0)
                    {
                        if (!countedSource) { countedSource = true; }
                        string rest = norm[(txtIdx + "TextAsset/".Length)..];
                        int at = rest.LastIndexOf('@');
                        string assetName = at > 0 ? rest[..at] : Path.GetFileNameWithoutExtension(rest);
                        if (assetName.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("unity:ta:" + assetName))
                            emit(new StaticSymbolMatch(assetName, "UnityTextAsset", "TextAsset", $"{relPack}!{norm}"));
                    }
                    return !isFull();
                }, ct);
                if (countedSource) sources++;
            }
        }

        // 6e. Packed Godot .pck / embedded-PCK .exe -> compiled .gdc (GDSC bytecode) & plaintext .gd GDScript symbols
        if (!isFull())
        {
            var pckProvider = new GodotPckGamePackProvider();
            foreach (string pck in pckProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4), ct))
            {
                if (isFull()) break;
                string relPck = MakeRedactedRelativePath(gameRoot, pck);
                int localSources = 0;
                GodotPckGamePackProvider.CollectScriptEntries(pck, maxFiles: 32, maxEntryBytes: GodotGdscBytecodeReader.MaxReadBytes, (entryPath, bytes) =>
                {
                    if (isFull()) return;
                    string src = $"{relPck}!{entryPath}";
                    if (entryPath.EndsWith(".gdc", StringComparison.OrdinalIgnoreCase))
                    {
                        var idents = GodotGdscBytecodeReader.TryParseGdcIdentifiers(bytes, maxIdentifiers: 1024);
                        if (idents.Count == 0) return;
                        localSources++;
                        foreach (string id in idents)
                        {
                            if (isFull()) break;
                            if (id.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("gdc:" + id))
                                emit(new StaticSymbolMatch(id, "GodotGdscIdent", "GDScriptBytecode", src));
                        }
                    }
                    else if (entryPath.EndsWith(".gd", StringComparison.OrdinalIgnoreCase))
                    {
                        string text = Encoding.UTF8.GetString(bytes);
                        var syms = GodotGdscBytecodeReader.ExtractGdScriptSymbols(text, maxSymbols: 512);
                        if (syms.Count == 0) return;
                        localSources++;
                        foreach (var sym in syms)
                        {
                            if (isFull()) break;
                            if (sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase) && seen.Add("gd:" + sym.Kind + ":" + sym.Name))
                                emit(new StaticSymbolMatch(sym.Name, "GodotGd" + sym.Kind, "GDScript", src));
                        }
                    }
                    else if (entryPath.EndsWith(".tscn", StringComparison.OrdinalIgnoreCase)
                        || entryPath.EndsWith(".tres", StringComparison.OrdinalIgnoreCase))
                    {
                        string text = Encoding.UTF8.GetString(bytes);
                        var syms = GodotGdscBytecodeReader.ExtractTscnTresSymbols(text, maxSymbols: 512);
                        if (syms.Count == 0) return;
                        localSources++;
                        foreach (var sym in syms)
                        {
                            if (isFull()) break;
                            if (sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                && seen.Add("tscn:" + sym.Kind + ":" + sym.Container + ":" + sym.Name))
                            {
                                string container = string.IsNullOrEmpty(sym.ValuePreview)
                                    ? sym.Container
                                    : $"{sym.Container} = {sym.ValuePreview}";
                                emit(new StaticSymbolMatch(sym.Name, "Godot" + sym.Kind, container, src));
                            }
                        }
                    }
                }, ct);
                sources += localSources;
            }
        }

        // 6f. Packed ZIP/LOVE/PK3/PK4/PAK & loose plaintext .lua scripts -> function & scalar symbol index (zero execution)
        if (!isFull())
        {
            var zipProvider = new ZipGamePackProvider();
            foreach (string zip in zipProvider.DiscoverSources(gameRoot, new GamePackIndexBudget(MaxPacks: 4), ct))
            {
                if (isFull()) break;
                string relZip = MakeRedactedRelativePath(gameRoot, zip);
                int localSources = 0;
                ZipGamePackProvider.CollectLuaEntries(zip, maxFiles: 24, maxEntryBytes: LuaScriptSymbolReader.MaxReadBytes, (entryPath, bytes) =>
                {
                    if (isFull()) return;
                    var syms = LuaScriptSymbolReader.ExtractSymbols(bytes, maxSymbols: 256);
                    if (syms.Count == 0) return;
                    localSources++;
                    string src = $"{relZip}!{entryPath}";
                    foreach (var sym in syms)
                    {
                        if (isFull()) break;
                        if ((sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                            || sym.Container.Contains(query, StringComparison.OrdinalIgnoreCase))
                            && seen.Add("lua:" + sym.Kind + ":" + sym.Container + ":" + sym.Name))
                        {
                            string container = string.IsNullOrEmpty(sym.ValuePreview)
                                ? sym.Container
                                : $"{sym.Container} = {sym.ValuePreview}";
                            emit(new StaticSymbolMatch(sym.Name, "Lua" + sym.Kind, container, src));
                        }
                    }
                }, ct);
                sources += localSources;
            }
        }

        if (!isFull())
        {
            const int MaxLooseLuaFiles = 24;
            int looseInspected = 0;
            var luaQueue = new Queue<(string Dir, int Depth)>();
            luaQueue.Enqueue((gameRoot, 0));
            while (luaQueue.TryDequeue(out var cur) && looseInspected < MaxLooseLuaFiles && !isFull())
            {
                ct.ThrowIfCancellationRequested();
                IEnumerable<string> entries;
                try { entries = Directory.EnumerateFileSystemEntries(cur.Dir); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
                foreach (string entry in entries)
                {
                    ct.ThrowIfCancellationRequested();
                    if (looseInspected >= MaxLooseLuaFiles || isFull()) break;
                    FileAttributes attr;
                    try { attr = File.GetAttributes(entry); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { continue; }
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (cur.Depth < 3 && !name.StartsWith('.')
                            && !name.Equals("Saved", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("Saves", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals("Logs", StringComparison.OrdinalIgnoreCase)
                            && !name.Equals(".cheatl-backups", StringComparison.OrdinalIgnoreCase))
                            luaQueue.Enqueue((entry, cur.Depth + 1));
                        continue;
                    }
                    if (!name.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) continue;
                    try
                    {
                        var info = new FileInfo(entry);
                        if (!info.Exists || info.Length <= 0 || info.Length > LuaScriptSymbolReader.MaxReadBytes) continue;
                        byte[] raw;
                        using (var fs = new FileStream(entry, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        {
                            raw = ReadBoundedBytes(fs, LuaScriptSymbolReader.MaxReadBytes);
                        }
                        var syms = LuaScriptSymbolReader.ExtractSymbols(raw, maxSymbols: 256);
                        if (syms.Count == 0) continue;
                        looseInspected++;
                        sources++;
                        string src = MakeRedactedRelativePath(gameRoot, entry);
                        foreach (var sym in syms)
                        {
                            if (isFull()) break;
                            if ((sym.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                                || sym.Container.Contains(query, StringComparison.OrdinalIgnoreCase))
                                && seen.Add("lua:" + sym.Kind + ":" + sym.Container + ":" + sym.Name))
                            {
                                string container = string.IsNullOrEmpty(sym.ValuePreview)
                                    ? sym.Container
                                    : $"{sym.Container} = {sym.ValuePreview}";
                                emit(new StaticSymbolMatch(sym.Name, "Lua" + sym.Kind, container, src));
                            }
                        }
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
                }
            }
        }
    }

    static uint ComputeCrc32(ReadOnlySpan<byte> data) => SaveChecksumPatcher.ComputeCrc32(data);

    static uint ComputeAdler32(ReadOnlySpan<byte> data) => SaveChecksumPatcher.ComputeAdler32(data);
}
