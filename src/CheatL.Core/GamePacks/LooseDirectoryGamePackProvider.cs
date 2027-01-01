// SPDX-License-Identifier: GPL-3.0-or-later
using CheatL.Core.SaveFiles;

namespace CheatL.Core.GamePacks;

/// <summary>
/// Bounded, strictly read-only provider for loose config/script/data files inside a game installation directory.
/// </summary>
public sealed class LooseDirectoryGamePackProvider : IGamePackProvider
{
    static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "save", "saves", "savegame", "savegames", "saved", "savedata", "savefiles", "userdata", "profiles",
        "logs", "log", "screenshots", "movies", "videos", "audio", "music", "cache", "crash", "crashes",
        "anticheat", "easyanticheat", "battleye", ".git", ".cheatl-backups", "node_modules", "__pycache__"
    };

    public string ProviderId => "builtin.loose-dir";
    public string DisplayName => "散文件配置目录（只读）";
    public GamePackKind Kind => GamePackKind.LooseDirectory;
    public int Priority => 50;

    public bool CanHandle(string gameRootDirectory) =>
        !string.IsNullOrWhiteSpace(gameRootDirectory) && Directory.Exists(gameRootDirectory);

    public IReadOnlyList<string> DiscoverSources(
        string gameRootDirectory,
        GamePackIndexBudget budget,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        if (string.IsNullOrWhiteSpace(gameRootDirectory)) return [];
        string root = SavePaths.Normalize(gameRootDirectory);
        SavePaths.CheckLinks(root);
        return Directory.Exists(root) ? [root] : [];
    }

    public void CollectEntries(
        string sourcePath,
        GamePackIndexBudget budget,
        Func<GamePackEntry, Func<Stream>, bool> onEntry,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(onEntry);
        if (string.IsNullOrWhiteSpace(sourcePath) || !Directory.Exists(sourcePath)) return;

        string root = SavePaths.Normalize(sourcePath);
        SavePaths.CheckLinks(root);

        var candidates = new List<(string FullPath, GamePackEntry Meta)>();
        var queue = new Queue<(string Dir, int Depth)>();
        queue.Enqueue((root, 0));
        int visitedDirs = 0;

        while (queue.TryDequeue(out var current) && visitedDirs < 256 && candidates.Count < budget.MaxEntriesPerPack * 4)
        {
            cancellationToken.ThrowIfCancellationRequested();
            visitedDirs++;
            try
            {
                int entriesInDir = 0;
                foreach (string child in Directory.EnumerateFileSystemEntries(current.Dir).Take(512).Order(StringComparer.Ordinal))
                {
                    if (++entriesInDir > 512) break;
                    cancellationToken.ThrowIfCancellationRequested();
                    FileAttributes attr = File.GetAttributes(child);
                    if ((attr & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                        continue;

                    string name = Path.GetFileName(child);
                    if ((attr & FileAttributes.Directory) != 0)
                    {
                        if (current.Depth < budget.MaxDirectoryDepth
                            && !ExcludedDirectories.Contains(name)
                            && !name.StartsWith('.')
                            && !name.Replace("-", "", StringComparison.Ordinal).Contains("anticheat", StringComparison.OrdinalIgnoreCase))
                        {
                            queue.Enqueue((child, current.Depth + 1));
                        }
                        continue;
                    }

                    if (IsDocumentationName(name)) continue;
                    string rel = Path.GetRelativePath(root, child).Replace('\\', '/');
                    var format = GamePackFormatClassifier.ClassifyExtension(rel);
                    if (format == GamePackEntryFormat.Unknown) continue;

                    var info = new FileInfo(child);
                    if (info.Length <= 0 || info.Length > budget.MaxEntryBytes) continue;
                    int prio = GamePackFormatClassifier.ScoreEntryPath(rel, format, info.Length);
                    if (prio < 0) continue;

                    candidates.Add((child, new GamePackEntry(root, rel, info.Length, format, prio)));
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        }

        int delivered = 0;
        foreach (var (fullPath, meta) in candidates
            .OrderByDescending(x => x.Meta.Priority)
            .ThenBy(x => x.Meta.UncompressedBytes)
            .ThenBy(x => x.Meta.EntryPath, StringComparer.OrdinalIgnoreCase).ThenBy(x => x.Meta.EntryPath, StringComparer.Ordinal))
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (++delivered > budget.MaxEntriesPerPack) break;
            string captured = fullPath;
            if (!onEntry(meta, () =>
            {
                SavePaths.CheckLinks(captured);
                return new FileStream(captured, FileMode.Open, FileAccess.Read, FileShare.Read);
            }))
                break;
        }
    }

    static bool IsDocumentationName(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName)
            .Replace(" ", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal)
            .Replace("-", "", StringComparison.Ordinal)
            .ToLowerInvariant();
        return stem.StartsWith("readme", StringComparison.Ordinal)
            || stem.StartsWith("license", StringComparison.Ordinal)
            || stem.StartsWith("licence", StringComparison.Ordinal)
            || stem.StartsWith("copyright", StringComparison.Ordinal)
            || stem.StartsWith("changelog", StringComparison.Ordinal)
            || stem.StartsWith("thirdparty", StringComparison.Ordinal);
    }
}
