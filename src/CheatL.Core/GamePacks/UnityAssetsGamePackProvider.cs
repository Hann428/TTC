// SPDX-License-Identifier: GPL-3.0-or-later
using System.Text;
using System.Text.Json;
using AssetsTools.NET;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Strictly read-only, zero-extraction Unity serialized .assets and UnityFS .bundle provider
/// backed by AssetsTools.NET 3.0.6 (MIT). Reads TextAsset (ClassID 49) config/table payloads
/// and MonoScript (ClassID 115) bindings directly from serialized offsets without requiring
/// external classdata.tpk files.
/// </summary>
public sealed class UnityAssetsGamePackProvider : IGamePackProvider
{
    public const int ClassIdTextAsset = 49;
    public const int ClassIdMonoScript = 115;

    const long MaxAssetsFileBytes = 256L * 1024 * 1024;
    const long MaxBundleFileBytes = 64L * 1024 * 1024;
    const long MaxUnpackedBundleBytes = 32L * 1024 * 1024;
    const int MaxTextAssetBytes = 2 * 1024 * 1024;

    public string ProviderId => "builtin.unity.assets";
    public string DisplayName => "Unity 序列化资产与 AssetBundle（AssetsTools.NET·只读）";
    public GamePackKind Kind => GamePackKind.UnityAssets;
    public int Priority => 86;

    public bool CanHandle(string gameRootDirectory) =>
        DiscoverSources(gameRootDirectory, new GamePackIndexBudget(MaxPacks: 1)).Count > 0;

    public IReadOnlyList<string> DiscoverSources(
        string gameRootDirectory,
        GamePackIndexBudget budget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (string.IsNullOrWhiteSpace(gameRootDirectory)) return [];
        string root = SavePaths.Normalize(gameRootDirectory);
        SavePaths.CheckLinks(root);
        if (!Directory.Exists(root)) return [];

        var found = new List<string>();
        try
        {
            foreach (string sub in Directory.EnumerateDirectories(root).Order(StringComparer.Ordinal))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (found.Count >= budget.MaxPacks) break;
                FileAttributes dirAttr = File.GetAttributes(sub);
                if ((dirAttr & FileAttributes.ReparsePoint) != 0) continue;

                string dirName = Path.GetFileName(sub);
                if (!dirName.EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
                    continue;

                var candidates = new List<string>();
                string res = Path.Combine(sub, "resources.assets");
                if (File.Exists(res)) candidates.Add(res);
                string ggm = Path.Combine(sub, "globalgamemanagers.assets");
                if (File.Exists(ggm)) candidates.Add(ggm);

                try
                {
                    foreach (string sh in Directory.EnumerateFiles(sub, "sharedassets*.assets", SearchOption.TopDirectoryOnly)
                        .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                        .Take(8))
                    {
                        candidates.Add(sh);
                    }
                }
                catch { }

                string streaming = Path.Combine(sub, "StreamingAssets");
                if (Directory.Exists(streaming) && (File.GetAttributes(streaming) & FileAttributes.ReparsePoint) == 0)
                {
                    try
                    {
                        var dirs = new Queue<(string Path, int Depth)>();
                        dirs.Enqueue((streaming, 0));
                        while (dirs.Count > 0 && candidates.Count < budget.MaxPacks * 2)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var (curDir, depth) = dirs.Dequeue();
                            IEnumerable<string> files;
                            try { files = Directory.EnumerateFiles(curDir, "*.*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray(); }
                            catch { continue; }
                            foreach (string f in files)
                            {
                                if (candidates.Count >= budget.MaxPacks * 2) break;
                                string ext = Path.GetExtension(f);
                                if (ext.Equals(".bundle", StringComparison.OrdinalIgnoreCase) ||
                                    ext.Equals(".unity3d", StringComparison.OrdinalIgnoreCase))
                                {
                                    candidates.Add(f);
                                }
                            }
                            if (depth >= 6) continue;
                            IEnumerable<string> subDirs;
                            try { subDirs = Directory.EnumerateDirectories(curDir, "*", SearchOption.TopDirectoryOnly).Order(StringComparer.Ordinal).ToArray(); }
                            catch { continue; }
                            foreach (string child in subDirs)
                            {
                                try
                                {
                                    if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) == 0)
                                        dirs.Enqueue((child, depth + 1));
                                }
                                catch { }
                            }
                        }
                    }
                    catch { }
                }

                foreach (string file in candidates.Order(StringComparer.Ordinal))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (found.Count >= budget.MaxPacks) break;
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) != 0) continue;
                        var fi = new FileInfo(file);
                        bool isBundle = file.EndsWith(".bundle", StringComparison.OrdinalIgnoreCase) ||
                                        file.EndsWith(".unity3d", StringComparison.OrdinalIgnoreCase);
                        long cap = isBundle ? MaxBundleFileBytes : MaxAssetsFileBytes;
                        if (!fi.Exists || fi.Length <= 32 || fi.Length > cap) continue;
                        if (isBundle ? LooksLikeUnityBundle(file) : LooksLikeUnityAssets(file))
                            found.Add(file);
                    }
                    catch { }
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }

        return found;
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        try
        {
            if (LooksLikeUnityBundle(sourcePath))
                CollectFromBundle(sourcePath, budget, onEntry, cancellationToken);
            else
                CollectFromAssetsFile(sourcePath, budget, onEntry, cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException
            or EndOfStreamException or NotSupportedException or ArgumentException or IndexOutOfRangeException or OverflowException) { }
    }

    /// <summary>
    /// Fast read-only header probe returning the Unity engine version string and TypeTree flag from an .assets file.
    /// </summary>
    public static bool TryInspectUnityAssetsVersion(string assetsPath, out string unityVersion, out bool hasTypeTree)
    {
        unityVersion = "";
        hasTypeTree = false;
        try
        {
            using var fs = new FileStream(assetsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new AssetsFileReader(fs);
            var af = new AssetsFile();
            af.Read(reader);
            unityVersion = af.Metadata.UnityVersion ?? "";
            hasTypeTree = af.Metadata.TypeTreeEnabled;
            return !string.IsNullOrWhiteSpace(unityVersion);
        }
        catch
        {
            return false;
        }
    }

    static void CollectFromAssetsFile(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken ct)
    {
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new AssetsFileReader(fs);
        var af = new AssetsFile();
        af.Read(reader);
        int delivered = 0;
        DeliverAssetsFromFile(sourcePath, af, reader, prefix: "", budget, ref delivered, onEntry, ct);
    }

    const uint MaxUnityFsHeaderUncompressedBytes = 8u * 1024u * 1024u;

    public static bool HasSafeUnityBundleHeader(Stream fs)
    {
        if (fs == null || !fs.CanSeek || fs.Length < 24) return false;
        long savedPos = fs.Position;
        try
        {
            fs.Position = 0;
            byte[] hdr = new byte[(int)Math.Min(256L, fs.Length)];
            int read = fs.Read(hdr, 0, hdr.Length);
            if (read < 24) return false;

            if (read >= 8 && hdr.AsSpan(0, 8).SequenceEqual("UnityFS\0"u8))
            {
                int pos = 8;
                if (pos + 4 > read) return false;
                pos += 4; // formatVersion
                // Skip unityVersion & unityRevision null-terminated strings (each capped at 64 bytes)
                for (int s = 0; s < 2; s++)
                {
                    int nul = Array.IndexOf(hdr, (byte)0, pos, Math.Min(64, read - pos));
                    if (nul < 0) return false;
                    pos = nul + 1;
                }
                if (pos + 20 > read) return false;
                long totalSize = System.Buffers.Binary.BinaryPrimitives.ReadInt64BigEndian(hdr.AsSpan(pos, 8));
                uint compInfoSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(pos + 8, 4));
                uint uncompInfoSize = System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(hdr.AsSpan(pos + 12, 4));
                if (totalSize <= 0 || totalSize > 16L * 1024 * 1024 * 1024) return false;
                if (uncompInfoSize > MaxUnityFsHeaderUncompressedBytes) return false;
                if (compInfoSize > (ulong)fs.Length) return false;
                return true;
            }
            if (read >= 9 && (hdr.AsSpan(0, 9).SequenceEqual("UnityWeb\0"u8) || hdr.AsSpan(0, 9).SequenceEqual("UnityRaw\0"u8)))
            {
                // Cap legacy compressed UnityWeb/UnityRaw bundle sizes before AssetsTools.NET reads them
                return hdr[5] == (byte)'W'
                    ? fs.Length <= 16L * 1024 * 1024
                    : fs.Length <= 128L * 1024 * 1024;
            }
            return false;
        }
        finally
        {
            fs.Position = savedPos;
        }
    }

    static void CollectFromBundle(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken ct)
    {
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        if (!HasSafeUnityBundleHeader(fs)) return;
        using var reader = new AssetsFileReader(fs);
        var bundle = new AssetBundleFile();
        bundle.Read(reader);
        try
        {
            using var unpackedStream = TryUnpackBundleToMemory(bundle);
            if (unpackedStream == null) return;

            unpackedStream.Position = 0;
            using var unpackedReader = new AssetsFileReader(unpackedStream);
            var unpackedBundle = new AssetBundleFile();
            unpackedBundle.Read(unpackedReader);
            try
            {
                int delivered = 0;
                var names = unpackedBundle.GetAllFileNames();
                for (int i = 0; i < names.Count && delivered < budget.MaxEntriesPerPack; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    if (!unpackedBundle.IsAssetsFile(i)) continue;
                    unpackedBundle.GetFileRange(i, out long offset, out long length);
                    if (offset < 0 || length <= 0 || offset > unpackedStream.Length || length > unpackedStream.Length - offset) continue;

                    byte[] slice = new byte[length];
                    unpackedStream.Position = offset;
                    if (ReadFull(unpackedStream, slice) != length) continue;

                    using var innerMs = new MemoryStream(slice, writable: false);
                    using var innerReader = new AssetsFileReader(innerMs);
                    var af = new AssetsFile();
                    af.Read(innerReader);
                    string safeBundleMember = SanitizeAssetName(names[i], $"BundleFile_{i}");
                    if (!DeliverAssetsFromFile(sourcePath, af, innerReader, safeBundleMember + "/", budget, ref delivered, onEntry, ct))
                        break;
                }
            }
            finally { unpackedBundle.Close(); }
        }
        finally { bundle.Close(); }
    }

    static bool DeliverAssetsFromFile(
        string sourcePath,
        AssetsFile af,
        AssetsFileReader reader,
        string prefix,
        GamePackIndexBudget budget,
        ref int delivered,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken ct)
    {
        foreach (var info in af.AssetInfos)
        {
            ct.ThrowIfCancellationRequested();
            if (delivered >= budget.MaxEntriesPerPack)
                return false;

            int typeId = info.GetTypeId(af);
            if (typeId == ClassIdTextAsset)
            {
                if (!TryReadTextAssetHeader(af, reader, info, out string name, out int scriptLen, out string inferredExt))
                    continue;
                if (scriptLen <= 0 || scriptLen > Math.Min(budget.MaxEntryBytes, MaxTextAssetBytes))
                    continue;

                string safeName = SanitizeAssetName(name, $"TextAsset_{info.PathId}");
                string existingExt = Path.GetExtension(safeName);
                string vpath = (!string.IsNullOrEmpty(existingExt) && existingExt.Length <= 6 && string.IsNullOrEmpty(inferredExt))
                    ? $"{prefix}TextAsset/{safeName[..^existingExt.Length]}@{info.PathId}{existingExt}"
                    : $"{prefix}TextAsset/{safeName}@{info.PathId}{inferredExt}";
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(vpath)) continue;
                var format = GamePackFormatClassifier.ClassifyExtension(vpath);
                if (format == GamePackEntryFormat.Unknown)
                    format = GamePackEntryFormat.Ini; // Generic text config fallback
                int prio = Math.Max(15, GamePackFormatClassifier.ScoreEntryPath(vpath, format, scriptLen));

                var capturedInfo = info;
                var entry = new GamePackEntry(sourcePath, vpath, scriptLen, format, prio);
                delivered++;
                if (!onEntry(entry, () =>
                {
                    if (TryReadTextAssetBytes(af, reader, capturedInfo, out byte[] data))
                        return new MemoryStream(data, writable: false);
                    return Stream.Null;
                }))
                {
                    return false;
                }
            }
            else if (typeId == ClassIdMonoScript)
            {
                if (!TryReadMonoScriptSummary(af, reader, info, out string scriptName, out string className, out string ns, out string asmName))
                    continue;

                string safeClass = SanitizeAssetName(string.IsNullOrEmpty(ns) ? className : $"{ns}.{className}", $"MonoScript_{info.PathId}");
                string safeAsm = SanitizeAssetName(asmName, "Assembly");
                string vpath = $"{prefix}MonoScript/{safeAsm}/{safeClass}@{info.PathId}.json";
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(vpath)) continue;
                string payloadJson = JsonSerializer.Serialize(new
                {
                    unity_class = "MonoScript",
                    path_id = info.PathId,
                    name = scriptName,
                    @namespace = ns,
                    class_name = className,
                    assembly_name = asmName,
                    unity_version = af.Metadata.UnityVersion
                });
                byte[] payloadBytes = Encoding.UTF8.GetBytes(payloadJson);
                var entry = new GamePackEntry(sourcePath, vpath, payloadBytes.Length, GamePackEntryFormat.Json, 20);
                delivered++;
                if (!onEntry(entry, () => new MemoryStream(payloadBytes, writable: false)))
                    return false;
            }
        }
        return true;
    }

    static MemoryStream? TryUnpackBundleToMemory(AssetBundleFile bundle)
    {
        if (bundle.BlockAndDirInfo?.BlockInfos is not { Length: > 0 } blockInfos)
            return null;
        long totalSize = 0;
        foreach (var b in blockInfos)
        {
            totalSize += b.DecompressedSize;
            if (totalSize > MaxUnpackedBundleBytes)
                return null;
        }
        var ms = new MemoryStream((int)Math.Min(Math.Max(totalSize, 4096), MaxUnpackedBundleBytes));
        using var capped = new BoundedWriteStream(ms, MaxUnpackedBundleBytes);
        var writer = new AssetsFileWriter(capped);
        bundle.Unpack(writer);
        writer.Flush();
        return ms;
    }

    sealed class BoundedWriteStream(MemoryStream inner, long maxBytes) : Stream
    {
        public override bool CanRead => inner.CanRead;
        public override bool CanSeek => inner.CanSeek;
        public override bool CanWrite => true;
        public override long Length => inner.Length;
        public override long Position
        {
            get => inner.Position;
            set
            {
                if (value < 0 || value > maxBytes)
                    throw new InvalidDataException("Unity bundle unpack exceeded memory cap.");
                inner.Position = value;
            }
        }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin)
        {
            long next = origin switch
            {
                SeekOrigin.Begin => offset,
                SeekOrigin.Current => inner.Position + offset,
                SeekOrigin.End => inner.Length + offset,
                _ => throw new ArgumentOutOfRangeException(nameof(origin))
            };
            if (next < 0 || next > maxBytes)
                throw new InvalidDataException("Unity bundle unpack exceeded memory cap.");
            return inner.Seek(next, SeekOrigin.Begin);
        }
        public override void SetLength(long value)
        {
            if (value < 0 || value > maxBytes)
                throw new InvalidDataException("Unity bundle unpack exceeded memory cap.");
            inner.SetLength(value);
        }
        public override void Write(byte[] buffer, int offset, int count)
        {
            if (count < 0 || inner.Position > maxBytes - count)
                throw new InvalidDataException("Unity bundle unpack exceeded memory cap.");
            inner.Write(buffer, offset, count);
        }
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (inner.Position > maxBytes - buffer.Length)
                throw new InvalidDataException("Unity bundle unpack exceeded memory cap.");
            inner.Write(buffer);
        }
    }

    static bool TryReadTextAssetHeader(
        AssetsFile af,
        AssetsFileReader reader,
        AssetFileInfo info,
        out string name,
        out int scriptLength,
        out string inferredExt)
    {
        name = "";
        scriptLength = 0;
        inferredExt = ".txt";

        long start = info.GetAbsoluteByteOffset(af);
        long end = start + info.ByteSize;
        if (start < 0 || end > reader.BaseStream.Length || info.ByteSize < 8)
            return false;

        reader.Position = start;
        int nameLen = reader.ReadInt32();
        if (nameLen < 0 || nameLen > 512 || reader.Position + nameLen > end)
            return false;
        name = nameLen > 0 ? ReadUtf8(reader, nameLen) : "";
        reader.Align();

        if (reader.Position + 4 > end)
            return false;
        scriptLength = reader.ReadInt32();
        if (scriptLength < 0 || scriptLength > MaxTextAssetBytes || reader.Position + scriptLength > end)
            return false;

        int peekLen = Math.Min(scriptLength, 64);
        if (peekLen > 0)
            inferredExt = InferTextExtension(name, reader.ReadBytes(peekLen));
        return true;
    }

    static bool TryReadTextAssetBytes(AssetsFile af, AssetsFileReader reader, AssetFileInfo info, out byte[] payload)
    {
        payload = [];
        long start = info.GetAbsoluteByteOffset(af);
        long end = start + info.ByteSize;
        if (start < 0 || end > reader.BaseStream.Length || info.ByteSize < 8)
            return false;

        reader.Position = start;
        int nameLen = reader.ReadInt32();
        if (nameLen < 0 || nameLen > 512 || reader.Position + nameLen > end)
            return false;
        reader.Position += nameLen;
        reader.Align();

        if (reader.Position + 4 > end)
            return false;
        int scriptLen = reader.ReadInt32();
        if (scriptLen < 0 || scriptLen > MaxTextAssetBytes || reader.Position + scriptLen > end)
            return false;
        payload = reader.ReadBytes(scriptLen);
        return true;
    }

    static bool TryReadMonoScriptSummary(
        AssetsFile af,
        AssetsFileReader reader,
        AssetFileInfo info,
        out string name,
        out string className,
        out string ns,
        out string assemblyName)
    {
        name = ""; className = ""; ns = ""; assemblyName = "";
        long start = info.GetAbsoluteByteOffset(af);
        long end = start + info.ByteSize;
        if (start < 0 || end > reader.BaseStream.Length || info.ByteSize < 24)
            return false;

        reader.Position = start;
        if (!TryReadUnityString(reader, end, 256, out name)) return false;
        if (reader.Position + 20 > end) return false;
        reader.Position += 4; // m_ExecutionOrder
        long hashPos = reader.Position;

        reader.Position = hashPos + 16;
        if (TryReadUnityString(reader, end, 256, out className) &&
            TryReadUnityString(reader, end, 256, out ns) &&
            TryReadUnityString(reader, end, 256, out assemblyName) &&
            !string.IsNullOrWhiteSpace(className))
        {
            return true;
        }

        reader.Position = hashPos + 4;
        return TryReadUnityString(reader, end, 256, out className) &&
               TryReadUnityString(reader, end, 256, out ns) &&
               TryReadUnityString(reader, end, 256, out assemblyName) &&
               !string.IsNullOrWhiteSpace(className);
    }

    static string ReadUtf8(AssetsFileReader reader, int length)
    {
        byte[] raw = reader.ReadBytes(length);
        if (raw.Length != length || raw.AsSpan().Contains((byte)0)) throw new InvalidDataException();
        return GamePackIndexer.StrictUtf8.GetString(raw);
    }

    static bool TryReadUnityString(AssetsFileReader reader, long end, int maxLen, out string value)
    {
        value = "";
        if (reader.Position + 4 > end) return false;
        int len = reader.ReadInt32();
        if (len < 0 || len > maxLen || reader.Position + len > end) return false;
        value = len > 0 ? ReadUtf8(reader, len) : "";
        reader.Align();
        return true;
    }

    static string InferTextExtension(string assetName, ReadOnlySpan<byte> head)
    {
        string existing = Path.GetExtension(assetName);
        if (!string.IsNullOrEmpty(existing) && existing.Length <= 6)
            return "";

        int i = 0;
        if (head.Length >= 3 && head[0] == 0xEF && head[1] == 0xBB && head[2] == 0xBF) i = 3;
        while (i < head.Length && (head[i] == ' ' || head[i] == '\t' || head[i] == '\r' || head[i] == '\n')) i++;
        if (i < head.Length)
        {
            byte c = head[i];
            if (c == '{' || c == '[') return ".json";
            if (c == '<') return ".xml";
        }
        return ".txt";
    }

    static bool LooksLikeUnityBundle(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> magic = stackalloc byte[8];
            if (fs.Read(magic) < 7) return false;
            string s = Encoding.ASCII.GetString(magic[..7]);
            return s.Equals("UnityFS", StringComparison.Ordinal) ||
                   s.Equals("UnityWe", StringComparison.Ordinal) ||
                   s.Equals("UnityRa", StringComparison.Ordinal);
        }
        catch { return false; }
    }

    static bool LooksLikeUnityAssets(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new AssetsFileReader(fs);
            return AssetsFile.IsAssetsFile(reader, 0, fs.Length);
        }
        catch { return false; }
    }

    static string SanitizeAssetName(string raw, string fallback)
    {
        if (string.IsNullOrWhiteSpace(raw)) return fallback;
        var sb = new StringBuilder(Math.Min(raw.Length, 96));
        foreach (char c in raw)
        {
            if (sb.Length >= 96) break;
            sb.Append(c is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' or '\0' ? '_' : c);
        }
        string cleaned = sb.ToString().Trim();
        while (cleaned.Contains("..", StringComparison.Ordinal))
            cleaned = cleaned.Replace("..", "_", StringComparison.Ordinal);
        cleaned = cleaned.Trim(' ', '.');
        return cleaned.Length > 0 ? cleaned : fallback;
    }

    static int ReadFull(Stream s, byte[] buf)
    {
        int total = 0;
        while (total < buf.Length)
        {
            int n = s.Read(buf, total, buf.Length - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
