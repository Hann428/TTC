using System.Diagnostics;
using System.IO.Enumeration;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

public static partial class SaveFileLocator
{
    const int MaximumFiles = 100;
    const int MaximumDirectories = 500;
    const int MaximumEntries = 12000;
    const int MaximumDepth = 5;
    const int MaximumMatchedDepth = 10;
    static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(3.5);
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".sjson", ".jsonc", ".res", ".scn", ".asset", ".unity", ".prefab", ".pb", ".pbdata", ".protobuf", ".es3", ".sol", ".ndjson", ".jsonl", ".pkl", ".pickle", ".properties", ".json", ".ini", ".cfg", ".save", ".sav", ".gvas", ".tres", ".tscn", ".godot", ".dat",
        ".bin", ".br", ".sl2", ".lsv",
        ".xml", ".plist", ".rpgsave", ".rmmzsave", ".sqlite", ".sqlite3", ".db", ".s3db", ".b64", ".base64",
        ".zip", ".gz", ".gzip", ".zlib", ".deflate", ".zst", ".zstd", ".lz4", ".flz", ".fastlz", ".6pk", ".lz4b", ".odin", ".odin8", ".cs",
        ".msgpack", ".mpack", ".mpk", ".bson", ".cbor", ".nbt", ".nrbf", ".variant",
        ".rxdata", ".rvdata", ".rvdata2", ".kv", ".kv1", ".vdf", ".gamestate", ".ck3", ".eu4", ".hoi4", ".v3",
        ".lua", ".bplist", ".toml", ".yaml", ".yml", ".csv", ".tsv", ".ser", ".serialized"
    };
    static readonly HashSet<string> Excluded = new(StringComparer.OrdinalIgnoreCase)
    {
        ".git", "backup", "backups", "savebackup", "savebackups", "save_backup", "save_backups",
        "steam", "steamapps", "userdata", "chromium", "google", "microsoft", "mozilla"
    };

    // Snapshot enumeration metadata once. Parsers and editors still reopen and validate each selected file.
    internal readonly record struct Entry(string Path, FileAttributes Attributes, long Length, DateTime Written);
    internal static IEnumerable<Entry> Entries(string directory) =>
        new FileSystemEnumerable<Entry>(directory, static (ref FileSystemEntry item) =>
            new(item.ToFullPath(), item.Attributes, item.Length, item.LastWriteTimeUtc.UtcDateTime),
            new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });

    private static readonly Regex LowPriorityStemRegex = new(
        @"settings|keybind|bindings|controls|graphics|graphicoptions|inputmap|crash|cache|achievements?|preferences|config|options|telemetry|autosavemeta|备份|设置|成就|(^|[_-])(backup|bak|prefs|video|audio|input|log)($|[_-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SlotStemRegex = new(
        @"^(?:game[_-]?)?(?:slot|file|save(?:game|data)?|auto(?:save)?|quick(?:save)?|checkpoint|profile|存档|セーブ)(?:[_-][a-z]{1,6})?(?:[_ .-]?\d+)*$|(?:^|[_-])slot[_-]?\d+$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<string> Find(string filter, string? directory = null,
        CancellationToken cancellationToken = default, string? steamInstallRoot = null)
    {
        string term = filter.Trim();
        if (term.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) term = term[..^4];
        if (term.Length > 160 || term.Any(char.IsControl))
            throw new InvalidDataException("请填写 160 字符以内的存档目录或名称关键词。");
        if (directory == null && term.Length == 0)
            throw new InvalidDataException("扫描常见目录前请填写游戏名或进程名。");

        var elapsed = Stopwatch.StartNew();
        bool Continue()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return elapsed.Elapsed < TimeBudget;
        }
        bool ignoreFileName = false;
        string[] roots;
        if (directory != null)
        {
            string selected = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(directory));
            if (selected.Equals(Path.GetPathRoot(selected), SavePaths.Comparison))
                throw new InvalidDataException("请选择具体文件夹，不能搜索整盘。");
            SavePaths.CheckLinks(selected);
            roots = [selected];
        }
        else if (steamInstallRoot != null)
        {
            roots = SteamSaveRoots.Find(term, steamInstallRoot, Continue);
            ignoreFileName = true;
        }
        else roots = CommonRoots(term, Environment.GetFolderPath);

        var results = new Dictionary<string, (int Rank, DateTime Time)>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        var queue = new PriorityQueue<(string Path, int Depth, bool Scoped, bool SaveFolder, bool MediaFolder, int RootPrefixLen), int>();
        foreach (string root in roots)
        {
            string trimmedRoot = Path.TrimEndingDirectorySeparator(root);
            string name = Path.GetFileName(trimmedRoot);
            bool rootScoped = ignoreFileName
                || (directory != null && term.Length > 0 && name.Contains(term, StringComparison.OrdinalIgnoreCase))
                || (directory == null && steamInstallRoot == null && term.Length > 0 && name.Equals(term, StringComparison.OrdinalIgnoreCase));
            queue.Enqueue((root, 0, rootScoped, steamInstallRoot != null || SaveDirectories.Contains(name), MediaDirectories.Contains(name), trimmedRoot.Length), 1);
        }
        if (directory == null && steamInstallRoot == null && Continue())
        {
            foreach (string root in SteamSaveRoots.Find(term, null, Continue))
                queue.Enqueue((root, 0, true, true, false, Path.TrimEndingDirectorySeparator(root).Length), 0);
            if (term.Length > 0 && Continue())
            {
                foreach (string cloudRoot in SteamSaveRoots.FindCloudRootsForExecutable("", [term], null, Continue))
                    queue.Enqueue((cloudRoot, 0, true, true, false, Path.TrimEndingDirectorySeparator(cloudRoot).Length), 0);
                foreach (string epicRoot in MultiPlatformSaveRoots.FindEpicInstallSaveRoots([term], Continue))
                    queue.Enqueue((epicRoot, 0, true, true, false, Path.TrimEndingDirectorySeparator(epicRoot).Length), 0);
                foreach (string gogRoot in MultiPlatformSaveRoots.FindGogInstallSaveRoots([term], Continue))
                    queue.Enqueue((gogRoot, 0, true, true, false, Path.TrimEndingDirectorySeparator(gogRoot).Length), 0);
                foreach (string wgsRoot in MultiPlatformSaveRoots.FindXboxGamePassSaveRoots([term], Environment.GetFolderPath, Continue))
                    queue.Enqueue((wgsRoot, 0, true, true, false, Path.TrimEndingDirectorySeparator(wgsRoot).Length), 1);
            }
        }
        int folders = 0, entries = 0;
        while (queue.TryDequeue(out var item, out _))
        {
            if (!Continue() || ++folders > MaximumDirectories) break;
            try
            {
                SavePaths.CheckLinks(item.Path);
                foreach (var entry in Entries(item.Path))
                {
                    if (!Continue() || ++entries > MaximumEntries)
                        return Sort(results);
                    string file = entry.Path;
                    string name = Path.GetFileName(file);
                    if (name.StartsWith('.') || Excluded.Contains(name) || SavePaths.IsProtectedName(name)) continue;
                    if ((entry.Attributes & (FileAttributes.ReparsePoint | FileAttributes.System | FileAttributes.Hidden)) != 0)
                        continue;
                    ReadOnlySpan<char> relSpan = file.AsSpan(Math.Min(item.RootPrefixLen, file.Length));
                    bool matching = item.Scoped || term.Length == 0 || relSpan.Contains(term, StringComparison.OrdinalIgnoreCase);
                    if ((entry.Attributes & FileAttributes.Directory) != 0)
                    {
                        int depthLimit = matching ? MaximumMatchedDepth : MaximumDepth;
                        if (item.Depth < depthLimit)
                            queue.Enqueue((file, item.Depth + 1, item.Scoped || matching, item.SaveFolder || SaveDirectories.Contains(name),
                                item.MediaFolder || MediaDirectories.Contains(name), item.RootPrefixLen), matching ? 0 : 1);
                    }
                    else if (matching)
                    {
                        string ext = Path.GetExtension(file);
                        bool saveLikeExt = IsSaveLikeExtension(ext);
                        bool knownExt = Extensions.Contains(ext) || saveLikeExt
                            || name.Equals("gamestate", StringComparison.OrdinalIgnoreCase) || name.Equals("prefs", StringComparison.OrdinalIgnoreCase);
                        bool numberedSlot = !knownExt && (item.Depth <= 1 || item.SaveFolder) && LooksLikeNumberedSaveSlotFile(name, ext);
                        if (!knownExt && !numberedSlot) continue;
                        if (IsLikelyNonSaveRootAsset(name, ext, item.SaveFolder, item.MediaFolder))
                            continue;
                        long len = entry.Length;
                        if (len <= SaveFormatDetector.MaximumBytes && (!numberedSlot || len >= 64))
                        {
                            results.TryAdd(file, (SlotRank(file, len), entry.Written));
                        }
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException) { }
        }
        return Sort(results);
    }

    static string[] CommonRoots(string term, Func<Environment.SpecialFolder, string> folderPath)
    {
        string documents = folderPath(Environment.SpecialFolder.MyDocuments);
        string profile = folderPath(Environment.SpecialFolder.UserProfile);
        string roaming = folderPath(Environment.SpecialFolder.ApplicationData);
        string[] candidates =
        [
            !OperatingSystem.IsWindows() || profile.Length == 0 ? "" : Path.Combine(profile, "AppData", "LocalLow"),
            profile.Length == 0 ? "" : Path.Combine(profile, "Saved Games"),
            documents.Length == 0 ? "" : Path.Combine(documents, "My Games"),
            documents.Length == 0 || !SteamSaveRoots.IsLeafName(term) ? "" : Path.Combine(documents, term),
            roaming.Length == 0 ? "" : Path.Combine(roaming, "RenPy"),
            roaming,
            folderPath(Environment.SpecialFolder.LocalApplicationData)
        ];
        var roots = new List<string>();
        foreach (string candidate in candidates)
        {
            if (candidate.Length == 0) continue;
            try
            {
                string root = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(candidate));
                if (!root.Equals(Path.GetPathRoot(root), SavePaths.Comparison)) roots.Add(root);
            }
            catch (InvalidDataException) { }
        }
        return roots.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToArray();
    }

    static string[] Sort(Dictionary<string, (int Rank, DateTime Time)> paths) =>
        paths.OrderBy(p => p.Value.Rank).ThenByDescending(p => p.Value.Time)
            .ThenBy(p => p.Key, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Key, StringComparer.Ordinal)
            .Take(MaximumFiles).Select(p => p.Key).ToArray();

    static bool IsSaveLikeExtension(string ext) =>
        ext.Length is >= 5 and <= 24
        && ext.Contains("save", StringComparison.OrdinalIgnoreCase)
        && !ext.Contains("bak", StringComparison.OrdinalIgnoreCase)
        && !ext.Contains("backup", StringComparison.OrdinalIgnoreCase);

    // Rank before capping, otherwise a directory of settings can hide a later real slot.
    static int SlotRank(string path, long length)
    {
        if (length == 0) return 5;
        string stem = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        string parent = Path.GetFileName(Path.GetDirectoryName(path))?.ToLowerInvariant() ?? "";
        if (parent is "cache" or "crashes" or "logs" or "settings" or "config" or "shadercache" or "prefs" or "preferences" or "stats" or "bones_new"
            || LowPriorityStemRegex.IsMatch(stem))
            return 4;
        if (stem is "player" or "world_state" or "character" or "party" or "hero" or "gamestate" && length >= 256)
            return 0;
        if (SlotStemRegex.IsMatch(stem))
        {
            bool hasDigit = stem.Any(char.IsAsciiDigit);
            // Prioritize substantial numbered slot saves (e.g. game_save_1.dat 70KB, save_ft_1.sav 60KB)
            // ahead of tiny unnumbered slot index files (e.g. save.dat 152B).
            if (hasDigit && length >= 512) return 0;
            return length < 512 && !hasDigit ? 1 : 0;
        }
        string ext = Path.GetExtension(path).ToLowerInvariant();
        if (ext is ".sav" or ".save" or ".gvas" or ".rpgsave" or ".rmmzsave" || IsSaveLikeExtension(ext))
            return length >= 1024 ? 0 : 1;
        return SaveDirectories.Contains(parent) ? 2 : 3;
    }
}
