using System.Buffers.Binary;
using System.Diagnostics;
using System.Text;
using AssetsTools.NET;
using CheatL.Core.GamePacks;
using CheatL.Core.SaveFiles;

namespace CheatL.Core;

/// <summary>
/// Strictly read-only, zero-hardcode loader for official localization tables embedded inside
/// Unity serialized <c>.assets</c> and <c>UnityFS</c> bundle files (e.g. <c>resources.assets</c>).
/// Supports:
/// 1. I2 Localization (<c>I2.Loc.LanguageSourceAsset</c> / <c>LanguageSource</c> MonoBehaviours),
/// 2. Unity Localization StringTable and local SharedTableData,
/// 3. Unity <c>TextAsset</c> (ClassID 49) CSV/TSV/JSON/XML/PO/INI localization payloads.
/// </summary>
internal static partial class UnityAssetLocalizationLoader
{
    const int ClassIdTextAsset = 49;
    const int ClassIdMonoBehaviour = 114;
    const int ClassIdMonoScript = 115;

    const long MaxAssetsFileBytes = 256L * 1024 * 1024;
    const long MaxBundleFileBytes = 64L * 1024 * 1024;
    const long MaxUnpackedBundleBytes = 32L * 1024 * 1024;
    const int MaxTextAssetBytes = 4 * 1024 * 1024;
    const int MaxI2PayloadBytes = 32 * 1024 * 1024;
    const int MaxMonoBehavioursToScan = 65_536;

    internal static void LoadFromInstallDirectory(
        string installDirectory,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries,
        Stopwatch clock,
        TimeSpan budget)
    {
        if (string.IsNullOrWhiteSpace(installDirectory) || map.Count >= maxEntries || clock.Elapsed >= budget)
            return;

        var candidates = DiscoverUnityAssetFiles(installDirectory, clock, budget);
        if (candidates.Count == 0) return;

        foreach (var (filePath, isBundle) in candidates)
        {
            if (clock.Elapsed >= budget || map.Count >= maxEntries) break;
            try
            {
                SavePaths.CheckLinks(filePath);
                if (isBundle)
                    ScanBundleFile(filePath, aliases, map, maxEntries, clock, budget);
                else
                    ScanAssetsFilePath(filePath, aliases, map, maxEntries, clock, budget);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
                or EndOfStreamException or NotSupportedException or ArgumentException or IndexOutOfRangeException or OverflowException)
            {
            }
        }
    }

    static List<(string Path, bool IsBundle)> DiscoverUnityAssetFiles(string root, Stopwatch clock, TimeSpan budget)
    {
        var result = new List<(string Path, bool IsBundle)>();
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(root).Take(128).Order(StringComparer.Ordinal).Take(16))
            {
                if (clock.Elapsed >= budget) break;
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                SavePaths.CheckLinks(sub);
                string dirName = Path.GetFileName(sub);
                if (!dirName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase)) continue;

                void TryAddAsset(string path)
                {
                    try
                    {
                        if (!File.Exists(path) || (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) return;
                        SavePaths.CheckLinks(path);
                        long len = new FileInfo(path).Length;
                        if (len is > 32 and <= MaxAssetsFileBytes)
                            result.Add((path, false));
                    }
                    catch { }
                }

                // resources.assets holds I2Languages and embedded localization TextAssets in the vast majority of Unity games.
                TryAddAsset(Path.Combine(sub, "resources.assets"));
                try
                {
                    foreach (string sh in Directory.EnumerateFiles(sub, "sharedassets*.assets", SearchOption.TopDirectoryOnly)
                        .Take(128).OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Take(4))
                    {
                        TryAddAsset(sh);
                    }
                }
                catch { }
                TryAddAsset(Path.Combine(sub, "globalgamemanagers.assets"));

                string streaming = Path.Combine(sub, "StreamingAssets");
                if (Directory.Exists(streaming) && (File.GetAttributes(streaming) & FileAttributes.ReparsePoint) == 0)
                {
                    var bundles = new List<(string Path, int Score)>();
                    var dirs = new Queue<(string Dir, int Depth)>();
                    dirs.Enqueue((streaming, 0));
                    int visited = 0;
                    while (dirs.Count > 0 && visited < 64 && clock.Elapsed < budget)
                    {
                        var (curDir, depth) = dirs.Dequeue();
                        visited++;
                        try
                        {
                            foreach (string f in Directory.EnumerateFiles(curDir, "*.*", SearchOption.TopDirectoryOnly).Take(128))
                            {
                                string ext = Path.GetExtension(f);
                                if (!ext.Equals(".bundle", StringComparison.OrdinalIgnoreCase)
                                    && !ext.Equals(".unity3d", StringComparison.OrdinalIgnoreCase))
                                    continue;
                                if ((File.GetAttributes(f) & FileAttributes.ReparsePoint) != 0) continue;
                                long len = new FileInfo(f).Length;
                                if (len is <= 32 or > MaxBundleFileBytes) continue;
                                string low = f.ToLowerInvariant();
                                int score = low.Contains("loc", StringComparison.Ordinal) || low.Contains("lang", StringComparison.Ordinal)
                                    || low.Contains("i2", StringComparison.Ordinal) || low.Contains("string", StringComparison.Ordinal)
                                    || low.Contains("table", StringComparison.Ordinal) || low.Contains("i18n", StringComparison.Ordinal)
                                    ? 100 : 10;
                                bundles.Add((f, score));
                            }
                            if (depth < 5)
                            {
                                foreach (string child in Directory.EnumerateDirectories(curDir).Take(32))
                                {
                                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                                        dirs.Enqueue((child, depth + 1));
                                }
                            }
                        }
                        catch { }
                    }
                    foreach (var (bp, _) in bundles.OrderByDescending(b => b.Score).ThenBy(b => b.Path, StringComparer.Ordinal).Take(8))
                        result.Add((bp, true));
                }
                break; // One *_Data directory per game executable root.
            }
        }
        catch { }
        return result;
    }

    static void ScanAssetsFilePath(
        string assetsPath,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries,
        Stopwatch clock,
        TimeSpan budget)
    {
        using var fs = new FileStream(assetsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length > MaxAssetsFileBytes) return;
        using var reader = new AssetsFileReader(fs);
        var af = new AssetsFile();
        af.Read(reader);
        ScanAssetsFile(af, reader, aliases, map, maxEntries, clock, budget);
    }

    static void ScanBundleFile(
        string bundlePath,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries,
        Stopwatch clock,
        TimeSpan budget)
    {
        using var fs = new FileStream(bundlePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (fs.Length is <=32 or >MaxBundleFileBytes) return;
        if (!UnityAssetsGamePackProvider.HasSafeUnityBundleHeader(fs)) return;
        using var reader = new AssetsFileReader(fs);
        var bundle = new AssetBundleFile();
        bundle.Read(reader);
        try
        {
            if (bundle.BlockAndDirInfo?.BlockInfos is not { Length: > 0 } blockInfos) return;
            long totalSize = 0;
            foreach (var b in blockInfos)
            {
                totalSize += b.DecompressedSize;
                if (totalSize > MaxUnpackedBundleBytes) return;
            }
            using var unpackedMs = new MemoryStream((int)Math.Min(Math.Max(totalSize, 4096), MaxUnpackedBundleBytes));
            var writer = new AssetsFileWriter(unpackedMs);
            bundle.Unpack(writer);
            writer.Flush();
            if (unpackedMs.Length > MaxUnpackedBundleBytes) return;

            unpackedMs.Position = 0;
            using var unpackedReader = new AssetsFileReader(unpackedMs);
            var unpackedBundle = new AssetBundleFile();
            unpackedBundle.Read(unpackedReader);
            try
            {
                var names = unpackedBundle.GetAllFileNames();
                for (int i = 0; i < names.Count && clock.Elapsed < budget && map.Count < maxEntries; i++)
                {
                    if (!unpackedBundle.IsAssetsFile(i)) continue;
                    unpackedBundle.GetFileRange(i, out long offset, out long length);
                    if (offset < 0 || length <= 0 || offset > unpackedMs.Length || length > unpackedMs.Length - offset) continue;
                    byte[] slice = new byte[length];
                    unpackedMs.Position = offset;
                    int read = 0;
                    while (read < length)
                    {
                        int n = unpackedMs.Read(slice, read, (int)length - read);
                        if (n <= 0) break;
                        read += n;
                    }
                    if (read != length) continue;
                    using var innerMs = new MemoryStream(slice, writable: false);
                    using var innerReader = new AssetsFileReader(innerMs);
                    var af = new AssetsFile();
                    af.Read(innerReader);
                    ScanAssetsFile(af, innerReader, aliases, map, maxEntries, clock, budget);
                }
            }
            finally { unpackedBundle.Close(); }
        }
        finally { bundle.Close(); }
    }

    static void ScanAssetsFile(
        AssetsFile af,
        AssetsFileReader reader,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries,
        Stopwatch clock,
        TimeSpan budget)
    {
        var scripts = new Dictionary<long, string>();
        foreach (var info in af.AssetInfos)
        {
            if (clock.Elapsed >= budget) return;
            if (info.GetTypeId(af) != ClassIdMonoScript) continue;
            if (TryReadMonoScriptClassName(af, reader, info, out string className)
                && className is "LanguageSourceAsset" or "LanguageSource" or "StringTable" or "SharedTableData")
            {
                scripts[info.PathId] = className;
            }
        }

        var tableTypes = new Dictionary<int, string?>();
        string? Kind(AssetFileInfo info, int file, long script)
        {
            if (file == 0 && scripts.TryGetValue(script, out var type)) return type;
            if (!tableTypes.TryGetValue(info.TypeIdOrIndex, out type))
                tableTypes[info.TypeIdOrIndex] = type = TableKind(af, info);
            return type;
        }

        Dictionary<long,string>? LocalKeys(long id)
        {
            var target = af.Metadata.GetAssetInfo(id);
            if (target == null || target.GetTypeId(af) != ClassIdMonoBehaviour ||
                target.ByteSize is < 64 or > MaxI2PayloadBytes ||
                !TryReadMonoBehaviourHeader(af, reader, target, out int file, out long script, out _, out long body, out long end)
                || Kind(target, file, script) != "SharedTableData") return null;
            reader.Position = body;
            return ReadSharedTable(reader.ReadBytes((int)(end - body)));
        }

        int mbScanned = 0;
        foreach (var info in af.AssetInfos)
        {
            if (clock.Elapsed >= budget || map.Count >= maxEntries) break;
            int typeId = info.GetTypeId(af);
            if (typeId == ClassIdMonoBehaviour)
            {
                if (++mbScanned > MaxMonoBehavioursToScan) continue;
                if (info.ByteSize is < 64 or > MaxI2PayloadBytes) continue;
                if (!TryReadMonoBehaviourHeader(af, reader, info, out int scriptFileId, out long scriptPathId, out string assetName, out long bodyOffset, out long endOffset))
                    continue;

                string? kind = Kind(info, scriptFileId, scriptPathId);
                if (kind == "SharedTableData") continue;
                if (kind == "StringTable")
                {
                    if (!reader.BigEndian)
                    {
                        reader.Position = bodyOffset;
                        var table = reader.ReadBytes((int)(endOffset - bodyOffset));
                        if (table.Length == endOffset - bodyOffset)
                            TryParseStringTablePayload(table, aliases, map, maxEntries, LocalKeys);
                    }
                    continue;
                }
                if (kind == null && !LooksLikeI2AssetName(assetName))
                    continue;

                int bodyLen = (int)(endOffset - bodyOffset);
                if (bodyLen is < 32 or > MaxI2PayloadBytes) continue;
                reader.Position = bodyOffset;
                byte[] payload = reader.ReadBytes(bodyLen);
                if (payload.Length == bodyLen)
                    TryParseI2LanguageSourcePayload(payload, aliases, map, maxEntries);
            }
            else if (typeId == ClassIdTextAsset)
            {
                if (info.ByteSize is < 16 or > MaxTextAssetBytes + 1024) continue;
                if (!TryReadLocalizationTextAsset(af, reader, info, aliases, out string name, out string ext, out byte[] textBytes))
                    continue;
                try
                {
                    GameLocalizationResolver.ParseFile(ext, textBytes, aliases, map, name);
                }
                catch { }
            }
        }
    }

    static bool LooksLikeI2AssetName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 128) return false;
        string low = name.ToLowerInvariant();
        return low.Contains("i2lang", StringComparison.Ordinal)
            || low.Contains("languages", StringComparison.Ordinal)
            || low.Contains("langsource", StringComparison.Ordinal)
            || low.Contains("localization", StringComparison.Ordinal)
            || low.Contains("localisation", StringComparison.Ordinal)
            || low.Contains("translations", StringComparison.Ordinal);
    }

    static bool TryReadMonoScriptClassName(AssetsFile af, AssetsFileReader reader, AssetFileInfo info, out string className)
    {
        className = "";
        long start = info.GetAbsoluteByteOffset(af);
        long end = start + info.ByteSize;
        if (start < 0 || end > reader.BaseStream.Length || info.ByteSize is < 24 or > 4096) return false;
        reader.Position = start;
        if (!TryReadAlignedUtf8(reader, end, 256, out _)) return false; // m_Name
        if (reader.Position + 20 > end) return false;
        reader.Position += 20; // m_ExecutionOrder (4) + m_PropertiesHash (16)
        if (!TryReadAlignedUtf8(reader, end, 256, out className)) return false;
        return className.Length > 0;
    }

    static bool TryReadMonoBehaviourHeader(
        AssetsFile af,
        AssetsFileReader reader,
        AssetFileInfo info,
        out int scriptFileId,
        out long scriptPathId,
        out string assetName,
        out long bodyOffset,
        out long endOffset)
    {
        scriptFileId = 0;
        scriptPathId = 0;
        assetName = "";
        bodyOffset = 0;
        endOffset = 0;

        long start = info.GetAbsoluteByteOffset(af);
        endOffset = start + info.ByteSize;
        if (start < 0 || endOffset > reader.BaseStream.Length || info.ByteSize < 36) return false;

        reader.Position = start;
        // m_GameObject (PPtr: 4B fileId + 8B pathId) + m_Enabled (1B + 3B pad) = 16 bytes
        reader.Position += 16;
        scriptFileId = reader.ReadInt32();
        scriptPathId = reader.ReadInt64();
        if (!TryReadAlignedUtf8(reader, endOffset, 256, out assetName)) return false;
        bodyOffset = reader.Position;
        return bodyOffset < endOffset;
    }

    static bool TryReadLocalizationTextAsset(
        AssetsFile af,
        AssetsFileReader reader,
        AssetFileInfo info,
        string[] aliases,
        out string name,
        out string ext,
        out byte[] textBytes)
    {
        name = "";
        ext = "";
        textBytes = [];
        long start = info.GetAbsoluteByteOffset(af);
        long end = start + info.ByteSize;
        if (start < 0 || end > reader.BaseStream.Length || info.ByteSize < 16) return false;

        reader.Position = start;
        if (!TryReadAlignedUtf8(reader, end, 256, out name)) return false;
        if (string.IsNullOrWhiteSpace(name)) return false;
        string low = name.ToLowerInvariant();
        if (low.Contains("dialogue", StringComparison.Ordinal) || low.Contains("dialog", StringComparison.Ordinal)
            || low.Contains("cinematic", StringComparison.Ordinal) || low.Contains("tutorial", StringComparison.Ordinal)
            || low.Contains("credits", StringComparison.Ordinal) || low.Contains("subtitle", StringComparison.Ordinal))
            return false;

        bool looksLoc = GameLocalizationResolver.IsLanguageAsset(low) || low.Contains("loc", StringComparison.Ordinal) || low.Contains("lang", StringComparison.Ordinal)
            || low.Contains("i18n", StringComparison.Ordinal) || low.Contains("string", StringComparison.Ordinal)
            || low.Contains("translation", StringComparison.Ordinal) || low.Contains("text", StringComparison.Ordinal)
            || GameLocalizationResolver.MatchesLanguage(low, aliases);
        if (!looksLoc) return false;

        if (reader.Position + 4 > end) return false;
        int scriptLen = reader.ReadInt32();
        if (scriptLen is <= 8 or > MaxTextAssetBytes || reader.Position + scriptLen > end) return false;

        long dataPos = reader.Position;
        int peekLen = Math.Min(scriptLen, 128);
        byte[] peek = reader.ReadBytes(peekLen);
        ext = InferLocalizationExtension(name, peek);
        if (ext.Length == 0) return false;
        bool table = GameLocalizationResolver.IsLanguageAsset(low);
        if (table && ext == ".ini") ext = ".txt"; // keep the locale on generic key/value TextAssets
        bool multilingual = ext is ".csv" or ".tsv" || table && ext is ".json" or ".txt" or ".yaml" or ".yml";
        if (!multilingual && !GameLocalizationResolver.MatchesLanguage(low, aliases))
            return false;

        reader.Position = dataPos;
        textBytes = reader.ReadBytes(scriptLen);
        return textBytes.Length == scriptLen;
    }

    static string InferLocalizationExtension(string name, byte[] peek)
    {
        string rawExt = Path.GetExtension(name).ToLowerInvariant();
        if (rawExt is ".yaml" or ".yml" or ".txt" or ".json" or ".csv" or ".tsv" or ".xml" or ".po" or ".ini" or ".properties")
            return rawExt;
        int i = 0;
        if (peek.Length >= 3 && peek[0] == 0xEF && peek[1] == 0xBB && peek[2] == 0xBF) i = 3;
        while (i < peek.Length && peek[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n') i++;
        if (i >= peek.Length) return "";
        if (peek[i] is (byte)'{' or (byte)'[') return ".json";
        if (peek[i] == (byte)'<') return ".xml";
        string sample = Encoding.UTF8.GetString(peek, i, peek.Length - i);
        int nl = sample.IndexOf('\n');
        string firstLine = nl > 0 ? sample[..nl] : sample;
        if (firstLine.StartsWith("%YAML",StringComparison.Ordinal) || firstLine.StartsWith("MonoBehaviour:",StringComparison.Ordinal)) return ".yaml";
        if (firstLine.Contains('\t')) return ".tsv";
        if (firstLine.Contains(',')) return ".csv";
        if (firstLine.Contains("msgid ", StringComparison.Ordinal)) return ".po";
        if (firstLine.Contains('=')) return ".ini";
        return "";
    }

    static bool TryReadAlignedUtf8(AssetsFileReader reader, long end, int maxLen, out string text)
    {
        text = "";
        if (reader.Position + 4 > end) return false;
        int len = reader.ReadInt32();
        if (len < 0 || len > maxLen || reader.Position + len > end) return false;
        if (len > 0)
        {
            byte[] raw = reader.ReadBytes(len);
            if (raw.Length != len) return false;
            text = Encoding.UTF8.GetString(raw);
        }
        int pad = (4 - (len & 3)) & 3;
        if (reader.Position + pad > end) return false;
        reader.Position += pad;
        return true;
    }

    /// <summary>
    /// Parses the serialized body of an I2 Localization <c>LanguageSourceAsset</c> / <c>LanguageSource</c>
    /// MonoBehaviour (bytes immediately following <c>m_Name</c>) and extracts all display terms for the
    /// requested language aliases. Self-verifies <c>mLanguages.Count</c> against parsed term language arrays
    /// so non-I2 MonoBehaviours fail closed with zero false positives.
    /// </summary>
    internal static bool TryParseI2LanguageSourcePayload(
        ReadOnlySpan<byte> payload,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries)
    {
        if (payload.Length < 32) return false;

        // Build bounded candidate offsets where mTerms.Count can start across I2 Localization versions:
        // Standard v2.8+: [4B flags][mAssets PPtr[] (4B count + count*12B)][optional 4B GoogleLiveSyncIsUptoDate][mTerms]
        var candidateOffsets = new List<int>(8);
        if (payload.Length >= 16)
        {
            int mAssetsCount = BinaryPrimitives.ReadInt32LittleEndian(payload.Slice(4, 4));
            if (mAssetsCount is >= 0 and <= 4096)
            {
                long afterAssets = 8L + mAssetsCount * 12L;
                if (afterAssets + 8 <= payload.Length)
                {
                    candidateOffsets.Add((int)afterAssets + 4);
                    candidateOffsets.Add((int)afterAssets);
                }
            }
        }
        foreach (int probe in new[] { 12, 8, 4, 16, 0 })
        {
            if (probe + 8 <= payload.Length && !candidateOffsets.Contains(probe))
                candidateOffsets.Add(probe);
        }

        foreach (int startOffset in candidateOffsets)
        {
            if (TryDecodeI2FromTermsOffset(payload, startOffset, aliases, map, maxEntries))
                return true;
        }
        return false;
    }

    static bool TryDecodeI2FromTermsOffset(
        ReadOnlySpan<byte> payload,
        int offset,
        string[] aliases,
        Dictionary<string, string> map,
        int maxEntries)
    {
        int cur = offset;
        if (!TryReadI32(payload, ref cur, out int termCount) || termCount is < 1 or > 65_536)
            return false;

        var terms = new List<(string Term, string[] Languages)>(Math.Min(termCount, 4096));
        int observedLangCols = 0;

        for (int ti = 0; ti < termCount; ti++)
        {
            if (!TryReadAlignedString(payload, ref cur, 512, out string term)) return false;
            if (!TryReadI32(payload, ref cur, out int termType) || termType is < 0 or > 32) return false;
            if (!TryReadI32(payload, ref cur, out int langCount) || langCount is < 0 or > 64) return false;

            string[] langs = langCount == 0 ? [] : new string[langCount];
            for (int li = 0; li < langCount; li++)
            {
                if (!TryReadAlignedString(payload, ref cur, 16_384, out string val)) return false;
                langs[li] = val;
            }
            if (langCount > observedLangCols) observedLangCols = langCount;

            if (!TryReadI32(payload, ref cur, out int flagCount) || flagCount is < 0 or > 64) return false;
            int flagBytes = (flagCount + 3) & ~3;
            if (cur + flagBytes > payload.Length) return false;
            cur += flagBytes;

            if (!TryReadI32(payload, ref cur, out int touchCount) || touchCount is < 0 or > 64) return false;
            for (int t = 0; t < touchCount; t++)
            {
                if (!TryReadAlignedString(payload, ref cur, 16_384, out _)) return false;
            }

            if (term.Length > 0 && langCount > 0)
                terms.Add((term, langs));
        }

        if (terms.Count == 0 || observedLangCols == 0) return false;

        // Post-mTerms fields in LanguageSourceData:
        // CaseInsensitiveTerms (bool+3B pad = 4B), OnMissingTranslation (int32), mTerm_AppName (aligned string), mLanguages (List<LanguageData>)
        if (!TryReadI32(payload, ref cur, out int caseInsensitive) || caseInsensitive is < 0 or > 1) return false;
        if (!TryReadI32(payload, ref cur, out int onMissing) || onMissing is < 0 or > 8) return false;
        if (!TryReadAlignedString(payload, ref cur, 256, out _)) return false; // mTerm_AppName

        if (!TryReadI32(payload, ref cur, out int langDefCount) || langDefCount is < 1 or > 64) return false;
        if (langDefCount != observedLangCols) return false;

        var langDefs = new List<(string Name, string Code, byte Flags)>(langDefCount);
        for (int i = 0; i < langDefCount; i++)
        {
            if (!TryReadAlignedString(payload, ref cur, 128, out string langName)) return false;
            if (!TryReadAlignedString(payload, ref cur, 32, out string langCode)) return false;
            if (!TryReadI32(payload, ref cur, out int langFlags)) return false;
            langDefs.Add((langName, langCode, (byte)(langFlags & 0xFF)));
        }

        int targetCol = SelectLanguageColumn(langDefs, aliases);
        if (map is GameLocalizationResolver.NameCatalog catalog)
        {
            int en = SelectLanguageColumn(langDefs, ["en","en-us","english"]);
            if (en >= 0 && en != targetCol)
                foreach (var (term, langs) in terms)
                    if (en < langs.Length) AddLocalizedTerm(catalog.English, term, langs[en], maxEntries);
        }
        if (targetCol < 0) return false;

        // Two-pass emission: entity/item/part/unit/spell/artifact/building/recipe categories first,
        // so bare leaf IDs (e.g. "SkeletonHead" from "Parts/SkeletonHead") never get shadowed by UI strings.
        var secondary = new List<(string Term, string Val)>();
        foreach (var (term, langs) in terms)
        {
            if (map.Count >= maxEntries) break;
            if (targetCol >= langs.Length) continue;
            string val = langs[targetCol];
            if (string.IsNullOrWhiteSpace(val)) continue;
            if (IsSkippedI2Term(term)) continue;

            if (IsPrimaryEntityCategory(term))
            {
                AddI2Term(map, term, val, allowCategoryLeaf: true, maxEntries);
            }
            else
            {
                secondary.Add((term, val));
            }
        }
        foreach (var (term, val) in secondary)
        {
            if (map.Count >= maxEntries) break;
            AddI2Term(map, term, val, allowCategoryLeaf: false, maxEntries);
        }

        return true;
    }

    static int SelectLanguageColumn(List<(string Name, string Code, byte Flags)> langDefs, string[] aliases)
    {
        // Pass 1: Match explicit ISO/locale code (e.g. "zh-CN", "zh-TW", "en", "ja", "ko", "ru", "es").
        for (int i = 0; i < langDefs.Count; i++)
        {
            var (name, code, flags) = langDefs[i];
            if (string.IsNullOrWhiteSpace(code)) continue;
            if (name.Equals("Key", StringComparison.OrdinalIgnoreCase) || name.Equals("Description", StringComparison.OrdinalIgnoreCase)) continue;
            if ((flags & 1) != 0 && langDefs.Count > 2) continue; // I2 disabled/metadata column flag
            if (GameLocalizationResolver.MatchesLanguage(code, aliases))
                return i;
        }
        // Pass 2: Match language display name (e.g. "Chinese (Simplified)", "Chinese (Traditional)", "English", "Japanese").
        for (int i = 0; i < langDefs.Count; i++)
        {
            var (name, _, flags) = langDefs[i];
            if (string.IsNullOrWhiteSpace(name)) continue;
            if (name.Equals("Key", StringComparison.OrdinalIgnoreCase) || name.Equals("Description", StringComparison.OrdinalIgnoreCase)) continue;
            if ((flags & 1) != 0 && langDefs.Count > 2) continue;
            if (GameLocalizationResolver.MatchesLanguage(name, aliases))
                return i;
        }
        return -1;
    }

    static bool IsSkippedI2Term(string term)
    {
        string low = term.ToLowerInvariant();
        if (low.StartsWith("tutor/", StringComparison.Ordinal) || low.StartsWith("tutorial/", StringComparison.Ordinal)
            || low.StartsWith("story/", StringComparison.Ordinal) || low.StartsWith("credits/", StringComparison.Ordinal)
            || low.StartsWith("dialog/", StringComparison.Ordinal) || low.StartsWith("dialogue/", StringComparison.Ordinal)
            || low.StartsWith("subtitle/", StringComparison.Ordinal))
            return true;
        if (low.EndsWith("desc", StringComparison.Ordinal) || low.EndsWith("_desc", StringComparison.Ordinal)
            || low.Contains("desc/", StringComparison.Ordinal))
            return true;
        return false;
    }

    static bool IsPrimaryEntityCategory(string term)
    {
        int slash = term.IndexOf('/');
        if (slash <= 0) return true;
        string cat = term[..slash].ToLowerInvariant();
        return cat is not ("ui" or "menu" or "settings" or "options" or "hud" or "tags" or "tips" or "hint" or "hints");
    }

    internal static void AddLocalizedTerm(Dictionary<string, string> map, string term, string val, int maxEntries)
    {
        if (map.Count < maxEntries && !string.IsNullOrWhiteSpace(val) && !IsSkippedI2Term(term))
            AddI2Term(map, term, val, IsPrimaryEntityCategory(term), maxEntries);
    }

    static void AddI2Term(Dictionary<string, string> map, string term, string val, bool allowCategoryLeaf, int maxEntries)
    {
        GameLocalizationResolver.AddNameEntry(map, term, val);
        if (!allowCategoryLeaf || map.Count >= maxEntries) return;
        int slash = term.LastIndexOf('/');
        if (slash > 0 && slash + 1 < term.Length)
        {
            string leaf = term[(slash + 1)..].Trim();
            if (leaf.Length >= 2)
            {
                GameLocalizationResolver.AddNameEntry(map, leaf, val);
                if (leaf.Length > 5 && leaf.EndsWith("Name", StringComparison.Ordinal) && !char.IsLower(leaf[^4]))
                    GameLocalizationResolver.AddNameEntry(map, leaf[..^4], val);
            }
        }
    }

    static bool TryReadI32(ReadOnlySpan<byte> data, ref int cur, out int value)
    {
        value = 0;
        if (cur < 0 || cur + 4 > data.Length) return false;
        value = BinaryPrimitives.ReadInt32LittleEndian(data.Slice(cur, 4));
        cur += 4;
        return true;
    }

    static bool TryReadAlignedString(ReadOnlySpan<byte> data, ref int cur, int maxLen, out string text)
    {
        text = "";
        if (!TryReadI32(data, ref cur, out int len) || len < 0 || len > maxLen) return false;
        int padded = (len + 3) & ~3;
        if (cur + padded > data.Length) return false;
        if (len > 0)
            text = Encoding.UTF8.GetString(data.Slice(cur, len));
        cur += padded;
        return true;
    }
}
