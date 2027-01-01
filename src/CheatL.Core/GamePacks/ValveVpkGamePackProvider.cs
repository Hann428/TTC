// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Text;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only provider for Valve Source / Source 2 VPK (v1 and v2) archives.
/// Parses the 0x55AA1234 header and three-level null-terminated directory tree (ext -> path -> file)
/// without extracting to disk, streaming preload bytes + embedded (0x7FFF) or numbered sibling (_NNN.vpk) data.
/// </summary>
public sealed class ValveVpkGamePackProvider : IGamePackProvider
{
    const uint VpkMagic = 0x55AA1234u;
    const ushort EmbeddedArchiveIndex = 0x7FFF;
    const ushort EntryTerminator = 0xFFFF;
    const uint MaxTreeBytes = 32 * 1024 * 1024;
    const int MaxEntries = 200_000;

    static readonly HashSet<string> ExcludedDirs = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "logs", "cache", "screenshots", "replay", "downloads", ".git" };

    public sealed record VpkEntry(
        string Path,
        uint Crc32,
        ushort ArchiveIndex,
        uint EntryOffset,
        uint EntryLength,
        long PreloadOffsetInDir,
        ushort PreloadLength,
        long EmbeddedDataBaseOffset);

    public string ProviderId => "builtin.valve.vpk";
    public string DisplayName => "Valve Source/Source 2 VPK 资源包（只读）";
    public GamePackKind Kind => GamePackKind.Custom;
    public int Priority => 89;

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

        var found = new List<(string Path, int Score)>();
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
                        if (item.Depth < 2 && !ExcludedDirs.Contains(name) && !name.StartsWith('.'))
                            queue.Enqueue((entry, item.Depth + 1));
                        continue;
                    }
                    if (!name.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase)) continue;
                    // Skip numbered data chunks (_000.vpk.._999.vpk) — only index _dir.vpk or standalone .vpk with VPK magic
                    if (HasVpkHeader(entry))
                    {
                        int score = name.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase) ? 100 : 80;
                        found.Add((entry, score));
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        return found
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Path, StringComparer.OrdinalIgnoreCase)
            .Take(budget.MaxPacks)
            .Select(x => x.Path)
            .ToArray();
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        var entries = ListVpkEntries(sourcePath, Math.Min(MaxEntries, budget.MaxEntriesPerPack * 16));
        int yielded = 0;
        foreach (var e in entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (yielded >= budget.MaxEntriesPerPack) break;
            long totalLen = (long)e.PreloadLength + e.EntryLength;
            if (totalLen <= 0 || totalLen > budget.MaxEntryBytes) continue;
            var fmt = ClassifyVpkEntry(e.Path);
            if (fmt == GamePackEntryFormat.Unknown) continue;
            int prio = GamePackFormatClassifier.ScoreEntryPath(e.Path, fmt, totalLen);
            if (prio < 0) continue;

            var meta = new GamePackEntry(sourcePath, e.Path, totalLen, fmt, prio);
            yielded++;
            var captured = e;
            bool cont = onEntry(meta, () => new MemoryStream(ReadVpkEntryBytes(sourcePath, captured, budget.MaxEntryBytes), writable: false));
            if (!cont) return;
        }
    }

    public static IReadOnlyList<VpkEntry> ListVpkEntries(string dirVpkPath, int maxEntries = MaxEntries)
    {
        if (string.IsNullOrWhiteSpace(dirVpkPath) || !File.Exists(dirVpkPath)) return [];
        try
        {
            using var fs = new FileStream(dirVpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 12) return [];
            Span<byte> hdr = stackalloc byte[28];
            int hdrRead = fs.Read(hdr);
            if (hdrRead < 12) return [];
            if (BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]) != VpkMagic) return [];
            uint version = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            uint treeLength = BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..12]);
            long headerLen = version switch { 1u => 12L, 2u when hdrRead >= 28 => 28L, _ => -1L };
            if (headerLen < 0 || treeLength == 0 || treeLength > MaxTreeBytes || headerLen + treeLength > fs.Length)
                return [];

            long embeddedBase = headerLen + treeLength;
            byte[] tree = new byte[treeLength];
            fs.Position = headerLen;
            if (ReadAll(fs, tree) != tree.Length) return [];

            var results = new List<VpkEntry>();
            int pos = 0;
            while (pos < tree.Length && results.Count < maxEntries)
            {
                string ext = ReadCString(tree, ref pos);
                if (ext.Length == 0) break;

                while (pos < tree.Length && results.Count < maxEntries)
                {
                    string dir = ReadCString(tree, ref pos);
                    if (dir.Length == 0) break;

                    while (pos < tree.Length && results.Count < maxEntries)
                    {
                        string file = ReadCString(tree, ref pos);
                        if (file.Length == 0) break;
                        if (pos + 18 > tree.Length) return results;

                        uint crc = BinaryPrimitives.ReadUInt32LittleEndian(tree.AsSpan(pos, 4));
                        ushort preloadBytes = BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(pos + 4, 2));
                        ushort archiveIndex = BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(pos + 6, 2));
                        uint entryOffset = BinaryPrimitives.ReadUInt32LittleEndian(tree.AsSpan(pos + 8, 4));
                        uint entryLength = BinaryPrimitives.ReadUInt32LittleEndian(tree.AsSpan(pos + 12, 4));
                        ushort terminator = BinaryPrimitives.ReadUInt16LittleEndian(tree.AsSpan(pos + 16, 2));
                        pos += 18;
                        if (terminator != EntryTerminator || pos + preloadBytes > tree.Length)
                            return results;

                        long preloadFileOffset = headerLen + pos;
                        pos += preloadBytes;

                        string relPath = BuildVpkPath(dir, file, ext);
                        if (relPath.Length > 0)
                            results.Add(new VpkEntry(relPath, crc, archiveIndex, entryOffset, entryLength, preloadFileOffset, preloadBytes, embeddedBase));
                    }
                }
            }
            return results;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }
    }

    public static byte[] ReadVpkEntryBytes(string dirVpkPath, VpkEntry entry, int maxBytes)
    {
        if (maxBytes <= 0) return [];
        int preloadCopy = Math.Min(entry.PreloadLength, maxBytes);
        int bodyCopy = (int)Math.Min(entry.EntryLength, (uint)Math.Max(0, maxBytes - preloadCopy));
        byte[] result = new byte[preloadCopy + bodyCopy];

        if (preloadCopy > 0)
        {
            using var dirFs = new FileStream(dirVpkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (entry.PreloadOffsetInDir >= 0 && entry.PreloadOffsetInDir + preloadCopy <= dirFs.Length)
            {
                dirFs.Position = entry.PreloadOffsetInDir;
                _ = ReadAll(dirFs, result.AsSpan(0, preloadCopy));
            }
        }

        if (bodyCopy > 0)
        {
            string? chunkPath = ResolveChunkPath(dirVpkPath, entry.ArchiveIndex);
            if (chunkPath != null && File.Exists(chunkPath) && (File.GetAttributes(chunkPath) & FileAttributes.ReparsePoint) == 0)
            {
                using var chunkFs = new FileStream(chunkPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                long offset = entry.ArchiveIndex == EmbeddedArchiveIndex
                    ? entry.EmbeddedDataBaseOffset + entry.EntryOffset
                    : entry.EntryOffset;
                if (offset >= 0 && offset + bodyCopy <= chunkFs.Length)
                {
                    chunkFs.Position = offset;
                    int got = ReadAll(chunkFs, result.AsSpan(preloadCopy, bodyCopy));
                    if (got < bodyCopy) Array.Resize(ref result, preloadCopy + got);
                }
                else
                {
                    Array.Resize(ref result, preloadCopy);
                }
            }
            else
            {
                Array.Resize(ref result, preloadCopy);
            }
        }
        return result;
    }

    static string? ResolveChunkPath(string dirVpkPath, ushort archiveIndex)
    {
        if (archiveIndex == EmbeddedArchiveIndex) return dirVpkPath;
        if (!dirVpkPath.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase)) return null;
        return $"{dirVpkPath[..^8]}_{archiveIndex:D3}.vpk";
    }

    static GamePackEntryFormat ClassifyVpkEntry(string path)
    {
        var fmt = GamePackFormatClassifier.ClassifyExtension(path);
        if (fmt != GamePackEntryFormat.Unknown) return fmt;
        // Valve KeyValues scripts/*.txt & resource/*.txt
        if (path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
            && (path.StartsWith("scripts/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("resource/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("cfg/", StringComparison.OrdinalIgnoreCase)))
        {
            return GamePackEntryFormat.BraceKv;
        }
        return GamePackEntryFormat.Unknown;
    }

    static bool HasVpkHeader(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length < 12) return false;
            Span<byte> hdr = stackalloc byte[8];
            if (fs.Read(hdr) != 8) return false;
            uint magic = BinaryPrimitives.ReadUInt32LittleEndian(hdr[0..4]);
            uint ver = BinaryPrimitives.ReadUInt32LittleEndian(hdr[4..8]);
            return magic == VpkMagic && ver is 1u or 2u;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    static string ReadCString(byte[] data, ref int pos)
    {
        int start = pos;
        while (pos < data.Length && data[pos] != 0) pos++;
        string s = Encoding.UTF8.GetString(data, start, pos - start);
        if (pos < data.Length) pos++; // consume null terminator
        return s;
    }

    static string BuildVpkPath(string dir, string file, string ext)
    {
        string d = dir == " " ? "" : dir.Trim().Replace('\\', '/').Trim('/');
        string f = file == " " ? "" : file.Trim().Replace('\\', '/');
        string e = ext == " " ? "" : ext.Trim();
        if (f.Length == 0 || f.Contains("..", StringComparison.Ordinal) || d.Contains("..", StringComparison.Ordinal))
            return "";
        if (e.Contains('/', StringComparison.Ordinal) || e.Contains('\\', StringComparison.Ordinal)
            || e.Contains(':', StringComparison.Ordinal) || e.Contains("..", StringComparison.Ordinal))
            return "";
        string full = d.Length > 0 ? $"{d}/{f}" : f;
        string result = e.Length > 0 ? $"{full}.{e}" : full;
        return ZipGamePackProvider.IsSafeArchiveEntryPath(result) ? result : "";
    }

    static int ReadAll(Stream s, Span<byte> dst)
    {
        int total = 0;
        while (total < dst.Length)
        {
            int n = s.Read(dst[total..]);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
