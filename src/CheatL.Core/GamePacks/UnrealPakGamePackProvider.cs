// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using CheatL.Core.SaveFiles;
using ZstdSharp;

namespace CheatL.Core.GamePacks;

public sealed record UnrealPakHeaderInfo(
    uint Version,
    long IndexOffset,
    long IndexSize,
    bool IsIndexEncrypted,
    IReadOnlyList<string> CompressionMethods,
    bool UsesOodle);

/// <summary>
/// Bounded, strictly read-only provider for unencrypted Unreal Engine .pak archives (v3..v9 direct index).
/// Locates the 0x5A6F12E1 Pak footer, checks encryption flags (failing closed on AES-encrypted indexes),
/// and streams selected uncompressed/zlib config entries (.ini, .json, .csv, .xml) on demand.
/// </summary>
public sealed class UnrealPakGamePackProvider : IGamePackProvider
{
    const uint PakMagic = 0x5A6F12E1u;
    const long MaxIndexBytes = 64L * 1024 * 1024;
    const int MaxEntryCount = 200_000;
    const int CompressionMethodNameSize = 32;

    static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "Saved", "Logs", "Engine", "Redist", "EasyAntiCheat", "BattlEye", ".git" };

    public static bool HasIoStoreArchives(string gameRootDirectory, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(gameRootDirectory)) return false;
        string root = SavePaths.Normalize(gameRootDirectory);
        SavePaths.CheckLinks(root);
        if (!Directory.Exists(root)) return false;

        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attr = File.GetAttributes(entry);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (item.Depth < 3 && !ExcludedDirs.Contains(name) && !name.StartsWith('.'))
                            queue.Enqueue((entry, item.Depth + 1));
                        continue;
                    }
                    if (Path.GetExtension(name).Equals(".utoc", StringComparison.OrdinalIgnoreCase)
                        && IsValidIoStorePair(entry))
                        return true;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
        return false;
    }

    static bool IsValidIoStorePair(string utocPath)
    {
        try
        {
            using var toc = new FileStream(utocPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            Span<byte> head = stackalloc byte[32];
            if (toc.Length < 32 || toc.Read(head) != 32) return false;
            if (!head[..16].SequenceEqual("-==--==--==--==-"u8)) return false;
            byte ver = head[16];
            uint headerSize = BinaryPrimitives.ReadUInt32LittleEndian(head[20..24]);
            uint entryCount = BinaryPrimitives.ReadUInt32LittleEndian(head[24..28]);
            if (ver is 0 or > 12 || headerSize is < 32 or > 4096 || headerSize > toc.Length || entryCount > 100_000_000)
                return false;
            string ucas = Path.ChangeExtension(utocPath, ".ucas");
            return File.Exists(ucas)
                && (File.GetAttributes(ucas) & FileAttributes.ReparsePoint) == 0
                && new FileInfo(ucas).Length > 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    public static UnrealPakHeaderInfo? InspectHeader(string pakPath)
    {
        try
        {
            using var fs = new FileStream(pakPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (!TryReadPakFooterRaw(fs, out uint version, out long indexOffset, out long indexSize, out bool isEncrypted, out string[] methods))
                return null;
            bool usesOodle = methods.Any(m => m.Contains("Oodle", StringComparison.OrdinalIgnoreCase));
            return new UnrealPakHeaderInfo(version, indexOffset, indexSize, isEncrypted, methods, usesOodle);
        }
        catch
        {
            return null;
        }
    }

    public string ProviderId => "builtin.unreal.pak";
    public string DisplayName => "Unreal PAK 资源包（未加密索引·只读）";
    public GamePackKind Kind => GamePackKind.UnrealPak;
    public int Priority => 88;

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
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (queue.TryDequeue(out var item))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!visited.Add(item.Dir)) continue;
            try
            {
                foreach (string entry in Directory.EnumerateFileSystemEntries(item.Dir))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attr = File.GetAttributes(entry);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;
                    string name = Path.GetFileName(entry);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (item.Depth < 3 && !ExcludedDirs.Contains(name) && !name.StartsWith('.'))
                            queue.Enqueue((entry, item.Depth + 1));
                        continue;
                    }
                    if (Path.GetExtension(name).Equals(".pak", StringComparison.OrdinalIgnoreCase)
                        && new FileInfo(entry).Length >= 64)
                    {
                        found.Add(entry);
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        return found
            .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
            .Take(budget.MaxPacks)
            .ToArray();
    }

    enum PakEntryFilterMode { TextConfig, Locres, Uasset }

    public static void CollectUassetEntries(
        string pakPath,
        string? queryHint,
        int maxFiles,
        int maxEntryBytes,
        Action<string, byte[]> onUasset,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pakPath) || !File.Exists(pakPath) || onUasset == null) return;
        maxFiles = Math.Clamp(maxFiles, 1, 24);
        maxEntryBytes = Math.Clamp(maxEntryBytes, 1024, UnrealUassetNameReader.MaxHeaderReadBytes);
        var budget = new GamePackIndexBudget(MaxPacks: 1, MaxEntriesPerPack: maxFiles, MaxEntryBytes: maxEntryBytes);
        int delivered = 0;
        try
        {
            CollectEntriesCore(pakPath, budget, (entry, openStream) =>
            {
                if (delivered >= maxFiles) return false;
                using var stream = openStream();
                using var ms = new MemoryStream((int)Math.Min(entry.UncompressedBytes, maxEntryBytes));
                byte[] buf = new byte[16384];
                int total = 0;
                int n;
                while (total < maxEntryBytes && (n = stream.Read(buf, 0, Math.Min(buf.Length, maxEntryBytes - total))) > 0)
                {
                    ms.Write(buf, 0, n);
                    total += n;
                }
                if (total >= 32)
                {
                    delivered++;
                    onUasset(entry.EntryPath, ms.ToArray());
                }
                return delivered < maxFiles;
            }, cancellationToken, PakEntryFilterMode.Uasset, queryHint);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ZstdException) { }
    }

    public static void CollectLocresEntries(
        string pakPath,
        int maxFiles,
        int maxEntryBytes,
        Action<string, byte[]> onLocres,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(pakPath) || !File.Exists(pakPath) || onLocres == null) return;
        maxFiles = Math.Clamp(maxFiles, 1, 16);
        maxEntryBytes = Math.Clamp(maxEntryBytes, 1024, UnrealLocresParser.MaxFileBytes);
        var budget = new GamePackIndexBudget(MaxPacks: 1, MaxEntriesPerPack: maxFiles, MaxEntryBytes: maxEntryBytes);
        int delivered = 0;
        try
        {
            CollectEntriesCore(pakPath, budget, (entry, openStream) =>
            {
                if (delivered >= maxFiles) return false;
                using var stream = openStream();
                using var ms = new MemoryStream((int)Math.Min(entry.UncompressedBytes, maxEntryBytes));
                byte[] buf = new byte[16384];
                int total = 0;
                int n;
                while (total < maxEntryBytes && (n = stream.Read(buf, 0, Math.Min(buf.Length, maxEntryBytes - total))) > 0)
                {
                    ms.Write(buf, 0, n);
                    total += n;
                }
                if (total >= 29)
                {
                    delivered++;
                    onLocres(entry.EntryPath, ms.ToArray());
                }
                return delivered < maxFiles;
            }, cancellationToken, PakEntryFilterMode.Locres, queryHint: null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ZstdException) { }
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
            CollectEntriesCore(sourcePath, budget, onEntry, cancellationToken, PakEntryFilterMode.TextConfig, queryHint: null);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or EndOfStreamException or ZstdException) { }
    }

    static bool TryScorePakEntry(string relPath, long uncompSize, PakEntryFilterMode mode, string? queryHint, out GamePackEntryFormat format, out int prio)
    {
        if (mode == PakEntryFilterMode.Locres)
        {
            format = GamePackEntryFormat.Unknown;
            prio = 100;
            return relPath.EndsWith(".locres", StringComparison.OrdinalIgnoreCase);
        }
        if (mode == PakEntryFilterMode.Uasset)
        {
            format = GamePackEntryFormat.Unknown;
            prio = 0;
            if (!relPath.EndsWith(".uasset", StringComparison.OrdinalIgnoreCase)
                && !relPath.EndsWith(".umap", StringComparison.OrdinalIgnoreCase))
                return false;
            prio = 50;
            if (!string.IsNullOrWhiteSpace(queryHint) && relPath.Contains(queryHint, StringComparison.OrdinalIgnoreCase))
                prio += 100;
            if (relPath.Contains("DataTable", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("DT_", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Stats", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Player", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Character", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Item", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Weapon", StringComparison.OrdinalIgnoreCase)
                || relPath.Contains("Attribute", StringComparison.OrdinalIgnoreCase))
                prio += 40;
            return true;
        }
        format = GamePackFormatClassifier.ClassifyExtension(relPath);
        if (format == GamePackEntryFormat.Unknown) { prio = -1; return false; }
        prio = GamePackFormatClassifier.ScoreEntryPath(relPath, format, uncompSize);
        return prio >= 0;
    }

    static void CollectEntriesCore(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken,
        PakEntryFilterMode mode = PakEntryFilterMode.TextConfig,
        string? queryHint = null)
    {
        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        if (!TryReadPakFooter(fs, out uint version, out long indexOffset, out long indexSize, out string[] compressionMethods))
            return;
        if (version is < 3u or > 11u) return;

        fs.Position = indexOffset;
        long indexEnd = indexOffset + indexSize;
        using var br = new BinaryReader(fs, Encoding.UTF8, leaveOpen: true);

        if (!TryReadFString(br, indexEnd, out string mountPoint)) return;
        if (fs.Position + 4 > indexEnd) return;
        int entryCount = br.ReadInt32();
        if (entryCount <= 0 || entryCount > MaxEntryCount) return;

        string cleanMount = mountPoint.Trim().Replace('\\', '/').TrimStart('.', '/');
        var selected = new List<(long DataOffset, long CompSize, long UncompSize, string Codec, IReadOnlyList<(long Start, long End)>? Blocks, GamePackEntry Meta)>();

        if (version >= 10u)
        {
            CollectEntriesV10Plus(fs, br, indexEnd, sourcePath, version, cleanMount, compressionMethods, budget, selected, cancellationToken, mode, queryHint);
        }
        else
        {
            for (int i = 0; i < entryCount; i++)
            {
                if ((i & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (fs.Position >= indexEnd) break;
                if (!TryReadFString(br, indexEnd, out string fileName)) break;
                if (fs.Position + 48 > indexEnd) break;

                long offset = br.ReadInt64();
                long compSize = br.ReadInt64();
                long uncompSize = br.ReadInt64();
                uint compMethod = br.ReadUInt32();
                fs.Position += 20; // SHA-1

                List<(long Start, long End)>? blocks = null;
                int blockCount = 0;
                if (compMethod != 0u)
                {
                    if (fs.Position + 4 > indexEnd) break;
                    blockCount = br.ReadInt32();
                    if (blockCount < 0 || blockCount > 4096 || fs.Position + blockCount * 16L > indexEnd) break;
                    blocks = new List<(long, long)>(blockCount);
                    for (int b = 0; b < blockCount; b++)
                    {
                        long bStart = br.ReadInt64();
                        long bEnd = br.ReadInt64();
                        blocks.Add((bStart, bEnd));
                    }
                }
                if (fs.Position + 5 > indexEnd) break;
                byte flags = br.ReadByte();
                _ = br.ReadUInt32(); // compressionBlockSize

                bool encrypted = (flags & 1) != 0;
                if (encrypted) continue;
                if (uncompSize <= 0 || uncompSize > budget.MaxEntryBytes) continue;
                if (compSize <= 0 || compSize > budget.MaxEntryBytes * 2L) continue;
                if (offset < 0 || offset >= indexOffset) continue;

                long localHeaderBytes = 53L + (compMethod != 0u ? (4L + blockCount * 16L) : 0L);
                string codec = ResolveSupportedCodec(version, compMethod, compressionMethods);
                if (codec.Length == 0) continue;

                long dataOffset;
                long dataSize;
                List<(long Start, long End)>? absBlocks = null;
                if (compMethod == 0u)
                {
                    dataOffset = offset + localHeaderBytes;
                    dataSize = compSize;
                    if (dataOffset < 0 || dataSize <= 0 || dataOffset + dataSize > fs.Length) continue;
                }
                else
                {
                    if (blocks == null || blocks.Count == 0) continue;
                    absBlocks = new List<(long, long)>(blocks.Count);
                    bool valid = true;
                    long totalBlockBytes = 0;
                    long maxTotalBlockBytes = budget.MaxEntryBytes * 2L;
                    foreach (var (bStart, bEnd) in blocks)
                    {
                        if (bStart < 0 || bEnd <= bStart) { valid = false; break; }
                        long spanLen = bEnd - bStart;
                        if (spanLen > maxTotalBlockBytes - totalBlockBytes) { valid = false; break; }
                        if (version >= 7u && bEnd > fs.Length - offset) { valid = false; break; }
                        long absS = version >= 7u ? offset + bStart : bStart;
                        long absE = version >= 7u ? offset + bEnd : bEnd;
                        if (absS < 0 || absE <= absS || absE > fs.Length) { valid = false; break; }
                        totalBlockBytes += spanLen;
                        absBlocks.Add((absS, absE));
                    }
                    if (!valid) continue;
                    dataOffset = absBlocks[0].Start;
                    dataSize = compSize;
                }

                string relPath = fileName.Replace('\\', '/').TrimStart('/');
                if (cleanMount.Length > 0 && !relPath.StartsWith(cleanMount, StringComparison.OrdinalIgnoreCase))
                    relPath = cleanMount.TrimEnd('/') + "/" + relPath;
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(relPath)) continue;

                if (!TryScorePakEntry(relPath, uncompSize, mode, queryHint, out var format, out int prio))
                    continue;

                selected.Add((dataOffset, dataSize, uncompSize, codec, absBlocks, new GamePackEntry(sourcePath, relPath, uncompSize, format, prio)));
            }
        }

        int delivered = 0;
        foreach (var item in selected
            .OrderByDescending(x => x.Meta.Priority)
            .ThenBy(x => x.Meta.UncompressedBytes)
            .ThenBy(x => x.Meta.EntryPath, StringComparer.OrdinalIgnoreCase))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++delivered > budget.MaxEntriesPerPack) break;
            var cur = item;
            if (!onEntry(cur.Meta, () => OpenEntryStream(fs, cur.DataOffset, cur.CompSize, cur.UncompSize, cur.Codec, cur.Blocks)))
                break;
        }
    }

    static void CollectEntriesV10Plus(
        FileStream fs,
        BinaryReader br,
        long indexEnd,
        string sourcePath,
        uint version,
        string cleanMount,
        string[] compressionMethods,
        GamePackIndexBudget budget,
        List<(long DataOffset, long CompSize, long UncompSize, string Codec, IReadOnlyList<(long Start, long End)>? Blocks, GamePackEntry Meta)> selected,
        CancellationToken cancellationToken,
        PakEntryFilterMode mode = PakEntryFilterMode.TextConfig,
        string? queryHint = null)
    {
        if (fs.Position + 12 > indexEnd) return;
        _ = br.ReadUInt64(); // PathHashSeed
        int hasPathHash = br.ReadInt32();
        if (hasPathHash != 0)
        {
            if (fs.Position + 36 > indexEnd) return;
            fs.Position += 36; // offset(8) + size(8) + sha1(20)
        }
        if (fs.Position + 4 > indexEnd) return;
        int hasFullDir = br.ReadInt32();
        long fullDirOffset = 0, fullDirSize = 0;
        if (hasFullDir != 0)
        {
            if (fs.Position + 36 > indexEnd) return;
            fullDirOffset = br.ReadInt64();
            fullDirSize = br.ReadInt64();
            fs.Position += 20;
        }
        if (fs.Position + 4 > indexEnd) return;
        int encodedSize = br.ReadInt32();
        if (encodedSize <= 0 || encodedSize > MaxIndexBytes || fs.Position + encodedSize > indexEnd) return;
        byte[] encoded = br.ReadBytes(encodedSize);

        if (hasFullDir == 0 || fullDirOffset < 0 || fullDirOffset >= fs.Length || fullDirSize <= 0 || fullDirSize > MaxIndexBytes || fullDirSize > fs.Length - fullDirOffset)
            return;

        byte[] dirBuf = new byte[fullDirSize];
        fs.Position = fullDirOffset;
        if (ReadFull(fs, dirBuf) != dirBuf.Length) return;

        using var dirMs = new MemoryStream(dirBuf, writable: false);
        using var dirBr = new BinaryReader(dirMs, Encoding.UTF8, leaveOpen: true);
        if (dirMs.Length < 4) return;
        int dirCount = dirBr.ReadInt32();
        if (dirCount < 0 || dirCount > 250_000) return;

        for (int d = 0; d < dirCount; d++)
        {
            if ((d & 63) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (!TryReadFString(dirBr, dirMs.Length, out string dirName)) break;
            if (dirMs.Position + 4 > dirMs.Length) break;
            int fileCount = dirBr.ReadInt32();
            if (fileCount < 0 || fileCount > 250_000) break;

            for (int f = 0; f < fileCount; f++)
            {
                if (!TryReadFString(dirBr, dirMs.Length, out string fileName)) return;
                if (dirMs.Position + 4 > dirMs.Length) return;
                int encPos = dirBr.ReadInt32();
                if (encPos < 0 || encoded.Length < 4 || encPos > encoded.Length - 4) continue;

                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(encPos, 4));
                int pos = encPos + 4;
                uint compMethod = (flags >> 23) & 0x3Fu;
                bool isOffset32 = (flags & (1u << 31)) != 0;
                bool isUncomp32 = (flags & (1u << 30)) != 0;
                bool isSize32 = (flags & (1u << 29)) != 0;
                bool encrypted = (flags & (1u << 22)) != 0;
                int blockCount = (int)((flags >> 6) & 0xFFFFu);
                if (encrypted) continue;

                int offWidth = isOffset32 ? 4 : 8;
                if (pos > encoded.Length - offWidth) continue;
                long offset = isOffset32 ? BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(pos, 4)) : BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(pos, 8));
                pos += offWidth;
                if (offset < 0 || offset >= fs.Length) continue;

                int uncompWidth = isUncomp32 ? 4 : 8;
                if (pos > encoded.Length - uncompWidth) continue;
                long uncompSize = isUncomp32 ? BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(pos, 4)) : BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(pos, 8));
                pos += uncompWidth;
                if (uncompSize <= 0 || uncompSize > budget.MaxEntryBytes) continue;

                long compSize = uncompSize;
                if (compMethod != 0u)
                {
                    if (pos + (isSize32 ? 4 : 8) > encoded.Length) continue;
                    compSize = isSize32 ? BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(pos, 4)) : BinaryPrimitives.ReadInt64LittleEndian(encoded.AsSpan(pos, 8));
                    pos += isSize32 ? 4 : 8;
                }
                if (compSize <= 0 || compSize > budget.MaxEntryBytes * 2L) continue;

                string codec = ResolveSupportedCodec(version, compMethod, compressionMethods);
                if (codec.Length == 0) continue;

                long localHeaderBytes = 53L + (compMethod != 0u ? (4L + blockCount * 16L) : 0L);
                if (offset > fs.Length - localHeaderBytes) continue;
                long dataOffset = offset + localHeaderBytes;
                List<(long Start, long End)>? absBlocks = null;
                if (compMethod != 0u)
                {
                    if (blockCount <= 0 || blockCount > 4096) continue;
                    absBlocks = new List<(long, long)>(blockCount);
                    if (blockCount == 1)
                    {
                        if (dataOffset < 0 || compSize <= 0 || compSize > fs.Length - dataOffset) continue;
                        absBlocks.Add((dataOffset, dataOffset + compSize));
                    }
                    else
                    {
                        if ((flags & 0x3Fu) == 0x3Fu)
                        {
                            if (pos + 4 > encoded.Length) continue;
                            pos += 4;
                        }
                        long cursor = dataOffset;
                        bool valid = true;
                        for (int b = 0; b < blockCount; b++)
                        {
                            if (pos + 4 > encoded.Length) { valid = false; break; }
                            uint bLen = BinaryPrimitives.ReadUInt32LittleEndian(encoded.AsSpan(pos, 4));
                            pos += 4;
                            if (bLen == 0 || cursor < 0 || bLen > fs.Length - cursor) { valid = false; break; }
                            absBlocks.Add((cursor, cursor + bLen));
                            cursor += bLen;
                        }
                        if (!valid) continue;
                    }
                }
                else if (dataOffset < 0 || compSize <= 0 || compSize > fs.Length - dataOffset)
                {
                    continue;
                }

                string cleanDir = dirName.Replace('\\', '/').Trim('/');
                string relPath = string.IsNullOrEmpty(cleanDir) ? fileName : cleanDir + "/" + fileName;
                if (cleanMount.Length > 0 && !relPath.StartsWith(cleanMount, StringComparison.OrdinalIgnoreCase))
                    relPath = cleanMount.TrimEnd('/') + "/" + relPath;
                if (!ZipGamePackProvider.IsSafeArchiveEntryPath(relPath)) continue;

                if (!TryScorePakEntry(relPath, uncompSize, mode, queryHint, out var format, out int prio))
                    continue;

                selected.Add((dataOffset, compSize, uncompSize, codec, absBlocks, new GamePackEntry(sourcePath, relPath, uncompSize, format, prio)));
            }
        }
    }

    static Stream OpenEntryStream(
        FileStream fs,
        long dataOffset,
        long compSize,
        long uncompSize,
        string codec,
        IReadOnlyList<(long Start, long End)>? blocks)
    {
        const int HardMaxOutputBytes = 4 * 1024 * 1024;
        int maxOut = (int)Math.Clamp(uncompSize, 1, HardMaxOutputBytes);
        if (codec == "None")
        {
            int toRead = (int)Math.Clamp(compSize, 0, maxOut);
            if (dataOffset < 0 || toRead <= 0 || toRead > fs.Length - dataOffset) return Stream.Null;
            var raw = new byte[toRead];
            fs.Position = dataOffset;
            int total = ReadFull(fs, raw);
            return new MemoryStream(raw, 0, total, writable: false);
        }

        var outMs = new MemoryStream(Math.Min(maxOut, 512 * 1024));
        var blockList = blocks ?? [(dataOffset, dataOffset + compSize)];
        long totalCompressedRead = 0;
        long maxTotalCompressed = HardMaxOutputBytes * 2L;
        foreach (var (bStart, bEnd) in blockList)
        {
            if (bStart < 0 || bEnd <= bStart || bEnd > fs.Length) { outMs.Dispose(); return Stream.Null; }
            long spanLen = bEnd - bStart;
            if (spanLen > maxTotalCompressed - totalCompressedRead) { outMs.Dispose(); return Stream.Null; }
            totalCompressedRead += spanLen;
            int len = (int)spanLen;
            byte[] raw = new byte[len];
            fs.Position = bStart;
            int got = ReadFull(fs, raw);
            if (got <= 0) break;

            int remainingBudget = maxOut - (int)outMs.Length;
            if (remainingBudget <= 0) { outMs.Dispose(); return Stream.Null; }

            try
            {
                if (codec == "Zlib")
                {
                    using var src = new MemoryStream(raw, 0, got, writable: false);
                    using var zs = new ZLibStream(src, CompressionMode.Decompress);
                    if (!CopyBounded(zs, outMs, remainingBudget)) { outMs.Dispose(); return Stream.Null; }
                }
                else if (codec == "Gzip")
                {
                    using var src = new MemoryStream(raw, 0, got, writable: false);
                    using var gs = new GZipStream(src, CompressionMode.Decompress);
                    if (!CopyBounded(gs, outMs, remainingBudget)) { outMs.Dispose(); return Stream.Null; }
                }
                else if (codec == "Zstd")
                {
                    using var src = new MemoryStream(raw, 0, got, writable: false);
                    using var ds = new DecompressionStream(src);
                    if (!CopyBounded(ds, outMs, remainingBudget)) { outMs.Dispose(); return Stream.Null; }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or ZstdException)
            {
                outMs.Dispose();
                return Stream.Null;
            }
        }
        outMs.Position = 0;
        return outMs;
    }

    static bool CopyBounded(Stream src, MemoryStream dst, int maxBytes)
    {
        byte[] tmp = new byte[8192];
        int copied = 0;
        while (true)
        {
            int n = src.Read(tmp, 0, tmp.Length);
            if (n <= 0) return true;
            if (copied > maxBytes - n) return false;
            dst.Write(tmp, 0, n);
            copied += n;
        }
    }

    static string ResolveSupportedCodec(uint pakVersion, uint compMethod, string[] compressionMethods)
    {
        if (compMethod == 0u) return "None";
        if (pakVersion < 8u)
        {
            return compMethod switch
            {
                1u => "Zlib",
                2u => "Gzip",
                _ => ""
            };
        }
        if (compressionMethods.Length == 0) return compMethod == 1u ? "Zlib" : "";
        int idx = (int)compMethod - 1;
        if (idx < 0 || idx >= compressionMethods.Length) return "";
        string name = compressionMethods[idx];
        if (name.Equals("Zlib", StringComparison.OrdinalIgnoreCase)) return "Zlib";
        if (name.Equals("Gzip", StringComparison.OrdinalIgnoreCase)) return "Gzip";
        if (name.Equals("Zstd", StringComparison.OrdinalIgnoreCase)) return "Zstd";
        return "";
    }

    static bool TryReadPakFooter(FileStream fs, out uint version, out long indexOffset, out long indexSize,
        out string[] compressionMethods)
    {
        if (!TryReadPakFooterRaw(fs, out version, out indexOffset, out indexSize, out bool encrypted, out compressionMethods))
            return false;
        return !encrypted;
    }

    static bool TryReadPakFooterRaw(FileStream fs, out uint version, out long indexOffset, out long indexSize,
        out bool isEncrypted, out string[] compressionMethods)
    {
        version = 0;
        indexOffset = 0;
        indexSize = 0;
        isEncrypted = false;
        compressionMethods = [];
        if (fs.Length < 44) return false;

        int tailLen = (int)Math.Min(256, fs.Length);
        byte[] tail = new byte[tailLen];
        fs.Position = fs.Length - tailLen;
        if (ReadFull(fs, tail) != tailLen) return false;

        for (int i = tailLen - 44; i >= 0; i--)
        {
            if (BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i, 4)) != PakMagic)
                continue;
            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(i + 4, 4));
            if (ver is < 3u or > 11u) continue;
            long off = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 8, 8));
            long sz = BinaryPrimitives.ReadInt64LittleEndian(tail.AsSpan(i + 16, 8));
            if (off <= 0 || off >= fs.Length || sz < 16 || sz > MaxIndexBytes || sz > fs.Length - off)
                continue;

            bool enc = ver >= 4u && i >= 1 && tail[i - 1] == 1;
            version = ver;
            indexOffset = off;
            indexSize = sz;
            isEncrypted = enc;

            if (ver >= 8u)
            {
                int tableStart = i + 44;
                int slotCount = (tailLen - tableStart) / CompressionMethodNameSize;
                if (slotCount is >= 1 and <= 5)
                {
                    var methods = new string[slotCount];
                    for (int s = 0; s < slotCount; s++)
                    {
                        var slotSpan = tail.AsSpan(tableStart + s * CompressionMethodNameSize, CompressionMethodNameSize);
                        int nul = slotSpan.IndexOf((byte)0);
                        methods[s] = Encoding.ASCII.GetString(nul < 0 ? slotSpan : slotSpan[..nul]).Trim();
                    }
                    compressionMethods = methods;
                }
            }
            return true;
        }
        return false;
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

    static bool TryReadFString(BinaryReader br, long limit, out string result)
    {
        result = "";
        if (br.BaseStream.Position + 4 > limit) return false;
        int len = br.ReadInt32();
        if (len == 0) return true;
        if (len > 0)
        {
            if (len > 1024 || br.BaseStream.Position + len > limit) return false;
            byte[] bytes = br.ReadBytes(len);
            if (bytes.Length != len || bytes[^1] != 0 || bytes.AsSpan(0,len-1).Contains((byte)0)) return false;
            try { result = GamePackIndexer.StrictUtf8.GetString(bytes, 0, len-1); }
            catch (DecoderFallbackException) { return false; }
            return true;
        }
        else
        {
            if (len == int.MinValue) return false;
            int chars = -len;
            long byteLen = chars * 2L;
            if (chars > 1024 || br.BaseStream.Position + byteLen > limit) return false;
            byte[] bytes = br.ReadBytes((int)byteLen);
            if (bytes.Length != byteLen || bytes[^1] != 0 || bytes[^2] != 0) return false;
            try { result = new UnicodeEncoding(false,false,true).GetString(bytes,0,bytes.Length-2); }
            catch (DecoderFallbackException) { return false; }
            return !result.Contains('\0');
        }
    }
}
