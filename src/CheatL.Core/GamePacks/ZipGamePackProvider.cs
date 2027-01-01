// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only provider for standard ZIP / PK3 / PK4 game asset packs.
/// Reads only the ZIP central directory and streams selected config/script entries on demand,
/// safely handling multi-gigabyte packs without loading archives into memory.
/// </summary>
public sealed class ZipGamePackProvider : IGamePackProvider
{
    static readonly HashSet<string> ArchiveExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".zip", ".pk3", ".pk4", ".pak", ".love", ".jar", ".scs" };

    public enum ArchiveStatus { Readable, Empty, Truncated, Invalid, Unavailable }

    // Only inspect the central directory. Callers can distinguish a damaged archive from zero matches.
    public static ArchiveStatus Inspect(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (file.Length < 22) return ArchiveStatus.Truncated;
            using var archive = new ZipArchive(file, ZipArchiveMode.Read);
            return archive.Entries.Count == 0 ? ArchiveStatus.Empty : ArchiveStatus.Readable;
        }
        catch (InvalidDataException) { return ArchiveStatus.Invalid; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ArchiveStatus.Unavailable; }
    }

    static bool HasZipSignature(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length < 22) return false;
            Span<byte> head = stackalloc byte[4];
            if (fs.Read(head) != 4) return false;
            // Standard local file header PK\x03\x04 or empty archive EOCD PK\x05\x06
            return head[0] == (byte)'P' && head[1] == (byte)'K'
                && ((head[2] == 3 && head[3] == 4) || (head[2] == 5 && head[3] == 6));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    static readonly HashSet<string> PreferredPackSubdirs = new(StringComparer.OrdinalIgnoreCase)
        { "packs", "pack", "data", "content", "assets", "resources", "mods", "base", "game" };

    static readonly HashSet<string> ExcludedSubdirs = new(StringComparer.OrdinalIgnoreCase)
        { "save", "saves", "savegame", "savegames", "logs", "log", "cache", "crash", "crashes",
          "screenshots", "movies", "videos", "anticheat", "easyanticheat", "battleye", ".git", ".cheatl-backups" };

    static readonly string[] LowPriorityArchiveTokens =
        ["audio", "sound", "music", "voice", "video", "movie", "cinematic", "shader", "shaders", "texture", "textures"];

    static readonly string[] HighPriorityArchiveTokens =
        ["data", "script", "scripts", "config", "configs", "logic", "table", "tables", "gamedata", "patch"];

    public string ProviderId => "builtin.zip";
    public string DisplayName => "ZIP 通用资源包（只读）";
    public GamePackKind Kind => GamePackKind.ZipArchive;
    public int Priority => 100;

    public bool CanHandle(string gameRootDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameRootDirectory) || !Directory.Exists(gameRootDirectory))
            return false;
        return DiscoverSources(gameRootDirectory, new GamePackIndexBudget(MaxPacks: 1)).Count > 0;
    }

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

        var found = new List<(string Path, int Score, long Length)>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        var visited = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        int maxDepth = Math.Min(budget.MaxDirectoryDepth, 2);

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
                        if (item.Depth < maxDepth && !ExcludedSubdirs.Contains(name) && !name.StartsWith('.'))
                        {
                            if (item.Depth == 0 || PreferredPackSubdirs.Contains(name))
                                queue.Enqueue((entry, item.Depth + 1));
                        }
                        continue;
                    }
                    string ext = Path.GetExtension(name);
                    if (!ArchiveExtensions.Contains(ext)) continue;
                    var info = new FileInfo(entry);
                    if (info.Length < 22) continue;
                    if (!ext.Equals(".zip", StringComparison.OrdinalIgnoreCase) && !HasZipSignature(entry))
                        continue;
                    int score = ScoreArchiveName(name, item.Dir);
                    found.Add((entry, score, info.Length));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        // Prefer data/config/script archives ahead of pure media/audio/video archives; among equals prefer smaller
        // patch packs first (which often hold focused gameplay tweaks) followed by the main data archive.
        return found
            .Where(x => x.Score > -50) // Skip obvious pure audio/video/shader-cache archives when indexing configs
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
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath)) return;

        using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return;
        }
        using var _ = archive;

        // Scan central directory headers (O(entries), zero entry decompression) and pick top-priority config entries.
        var selected = new List<(ZipArchiveEntry Entry, GamePackEntry Meta)>();
        int inspected = 0;
        int scanCap = Math.Max(budget.MaxEntriesPerPack * 16, 128_000);

        foreach (var entry in archive.Entries)
        {
            if ((inspected & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
            if (++inspected > scanCap) break;

            string fullName = entry.FullName;
            if (string.IsNullOrEmpty(fullName) || fullName.EndsWith('/') || fullName.EndsWith('\\'))
                continue;
            if (!IsSafeArchiveEntryPath(fullName)) continue;
            if (entry.Length <= 0 || entry.Length > budget.MaxEntryBytes) continue;

            var format = GamePackFormatClassifier.ClassifyExtension(fullName);
            if (format == GamePackEntryFormat.Unknown) continue;

            int entryPrio = GamePackFormatClassifier.ScoreEntryPath(fullName, format, entry.Length);
            if (entryPrio < 0) continue;

            selected.Add((entry, new GamePackEntry(sourcePath, fullName, entry.Length, format, entryPrio)));
        }

        // Process highest-signal config entries (resources, items, stats, entities, lua tables, json/xml/ini) first!
        int delivered = 0;
        foreach (var (entry, meta) in selected
            .OrderByDescending(x => x.Meta.Priority)
            .ThenBy(x => x.Meta.UncompressedBytes)
            .ThenBy(x => x.Meta.EntryPath, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Meta.EntryPath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++delivered > budget.MaxEntriesPerPack) break;
            if (!onEntry(meta, entry.Open)) break;
        }
    }

    /// <summary>
    /// Strictly read-only, bounded enumerator for .lua script entries inside standard ZIP / LOVE / PK3 / PK4 / PAK archives.
    /// Zero disk extraction; enforces per-entry compressed/uncompressed read cap to prevent zip-bomb amplification.
    /// </summary>
    public static void CollectLuaEntries(
        string sourcePath,
        int maxFiles,
        int maxEntryBytes,
        Action<string, byte[]> onScript,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(sourcePath) || !File.Exists(sourcePath) || maxFiles <= 0 || maxEntryBytes <= 0)
            return;
        int cappedMaxEntryBytes = Math.Min(maxEntryBytes, 4 * 1024 * 1024);
        try
        {
            CheatL.Core.SaveFiles.SavePaths.CheckLinks(sourcePath);
            using var fs = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            var candidates = new List<(ZipArchiveEntry Entry, int Priority)>();
            int inspected = 0;
            foreach (var entry in archive.Entries)
            {
                if ((inspected & 511) == 0) cancellationToken.ThrowIfCancellationRequested();
                if (++inspected > 128_000) break;
                string fullName = entry.FullName;
                if (string.IsNullOrEmpty(fullName) || fullName.EndsWith('/') || fullName.EndsWith('\\'))
                    continue;
                if (!fullName.EndsWith(".lua", StringComparison.OrdinalIgnoreCase)) continue;
                if (!IsSafeArchiveEntryPath(fullName)) continue;
                if (entry.Length <= 0 || entry.Length > cappedMaxEntryBytes) continue;
                int prio = GamePackFormatClassifier.ScoreEntryPath(fullName, GamePackEntryFormat.Lua, entry.Length);
                if (prio < 0) continue;
                candidates.Add((entry, prio));
            }

            int delivered = 0;
            foreach (var (entry, _) in candidates
                .OrderByDescending(x => x.Priority)
                .ThenBy(x => x.Entry.Length)
                .ThenBy(x => x.Entry.FullName, StringComparer.OrdinalIgnoreCase))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (delivered >= maxFiles) break;
                try
                {
                    using var st = entry.Open();
                    using var ms = new MemoryStream((int)Math.Min(entry.Length, cappedMaxEntryBytes));
                    byte[] buf = new byte[8192];
                    int total = 0;
                    bool truncated = false;
                    while (true)
                    {
                        int toRead = (int)Math.Min(buf.Length, (long)cappedMaxEntryBytes - total + 1L);
                        int n = st.Read(buf, 0, toRead);
                        if (n <= 0) break;
                        if (n > cappedMaxEntryBytes - total)
                        {
                            ms.Write(buf, 0, cappedMaxEntryBytes - total);
                            truncated = true;
                            break;
                        }
                        ms.Write(buf, 0, n);
                        total += n;
                    }
                    if (!truncated && total > 0)
                    {
                        delivered++;
                        onScript(entry.FullName.Replace('\\', '/'), ms.ToArray());
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    static int ScoreArchiveName(string fileName, string directory)
    {
        string lower = fileName.ToLowerInvariant();
        foreach (string low in LowPriorityArchiveTokens)
        {
            if (lower.Contains(low, StringComparison.Ordinal))
                return -100;
        }
        int score = 0;
        foreach (string high in HighPriorityArchiveTokens)
        {
            if (lower.Contains(high, StringComparison.Ordinal))
                score += 30;
        }
        string dirName = Path.GetFileName(directory);
        if (PreferredPackSubdirs.Contains(dirName)) score += 10;
        return score;
    }

    internal static bool IsSafeArchiveEntryPath(string entryPath)
    {
        if (entryPath.Length == 0 || entryPath.Length > 512) return false;
        if (entryPath[0] is '/' or '\\' || entryPath.Contains(':')) return false;
        foreach (string seg in entryPath.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (seg == "..") return false;
        }
        return true;
    }
}
