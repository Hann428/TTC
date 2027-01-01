using System.Diagnostics;
using System.IO.Compression;
using CheatL.Core.SaveFiles;

namespace CheatL.Core.DataTables;

public sealed record GameDataTableCandidate(string FilePath, string RelativePath, GameDataTableFormat Format,
    string FormatLabel, string EncodingName, int RecordCount, int FieldCount, double Score)
{
    public string Label => $"{RelativePath} · {FormatLabel} · {EncodingName} · {RecordCount} 条记录 · {FieldCount} 字段";
}

public sealed record GameDataTableDiscoveryResult(IReadOnlyList<GameDataTableCandidate> Candidates,
    int VisitedDirectories, int ExaminedFiles, TimeSpan Elapsed, bool LimitReached);

public static class GameDataTableDiscovery
{
    static readonly HashSet<string> Extensions = new(StringComparer.OrdinalIgnoreCase)
        { ".txt", ".ini", ".cfg", ".csv", ".tsv", ".json", ".xml", ".yaml", ".yml", ".toml" };
    static readonly HashSet<string> ExcludedDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "save", "saves", "savegame", "savegames", "saved", "savedata", "savefiles", "userdata", "profiles", "logs", "log", "screenshots", "movies", "videos", "audio",
          "music", "cache", "crash", "crashes", "anticheat", "easyanticheat", "battleye", ".git", ".cheatl-backups",
          "aa", "addressables", "il2cpp_data", "monobleedingedge", "analytics" };

    public static GameDataTableDiscoveryResult Discover(string installationDirectory, CancellationToken token = default,
        TimeSpan? timeBudget = null)
    {
        string root = SavePaths.Normalize(installationDirectory);
        SavePaths.CheckLinks(root);
        if (!Directory.Exists(root)) throw new DirectoryNotFoundException("游戏安装目录不存在。");
        TimeSpan budget = timeBudget ?? TimeSpan.FromMilliseconds(1200);
        var clock = Stopwatch.StartNew();
        var queue = new Queue<(string Path, int Depth)>(); queue.Enqueue((root, 0));
        var found = new List<GameDataTableCandidate>();
        var zipCandidates = new List<string>();
        int directories = 0, examined = 0; bool limited = false;
        while (queue.TryDequeue(out var directory))
        {
            if (token.IsCancellationRequested || clock.Elapsed >= budget || directories >= 128 || found.Count >= 64) { limited = true; break; }
            directories++;
            try
            {
                int entries = 0;
                foreach (var item in SaveFileLocator.Entries(directory.Path).Take(513).OrderBy(x => x.Path, StringComparer.Ordinal))
                {
                    if (++entries > 512 || token.IsCancellationRequested || clock.Elapsed >= budget || found.Count >= 64) { limited = true; break; }
                    string entry = item.Path;
                    var attributes = item.Attributes;
                    if ((attributes & FileAttributes.ReparsePoint) != 0) continue;
                    string name = Path.GetFileName(entry);
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (directory.Depth < 3 && !ExcludedDirectories.Contains(name) && !name.StartsWith('.')
                            && !name.Replace("-", "", StringComparison.Ordinal).Contains("anticheat", StringComparison.OrdinalIgnoreCase))
                        {
                            if (queue.Count < 128) queue.Enqueue((entry, directory.Depth + 1)); else limited = true;
                        }
                        continue;
                    }
                    string ext = Path.GetExtension(entry);
                    if (ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                    {
                        if (zipCandidates.Count < 4 && item.Length is >= 256 and <= GameDataTableParser.MaximumZipArchiveBytes
                            && !IsNonGameplayArchive(name))
                            zipCandidates.Add(entry);
                        continue;
                    }
                    if (!Extensions.Contains(ext) || IsDocumentation(name) || IsEngineManifest(name) || IsNonGameplayTable(name)) continue;
                    examined++;
                    try
                    {
                        long length = item.Length;
                        if (length == 0 || length > GameDataTableParser.MaximumBytes || !Sniff(entry)) continue;
                        var doc = GameDataTableParser.Open(entry);
                        int numeric = doc.Records.Sum(r => r.Fields.Count(f => f.IsNumeric));
                        // Single settings records are useful too, but prose with incidental '=' is not.
                        if (doc.Records.Count == 1 && doc.FieldCount < 2) continue;
                        double density = numeric / (double)Math.Max(1, doc.FieldCount);
                        string rel = Path.GetRelativePath(root, entry);
                        double score = doc.Records.Count + density * 20 + GameplayPathBonus(rel);
                        found.Add(new(entry, rel, doc.Format, doc.FormatLabel,
                            doc.EncodingName, doc.Records.Count, doc.FieldCount, score));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException) { }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        foreach (string zipPath in zipCandidates)
        {
            if (token.IsCancellationRequested || clock.Elapsed >= budget) { limited = true; break; }
            DiscoverZipEntries(root, zipPath, found, ref examined, clock, budget, token);
        }
        return new(found.OrderByDescending(c => c.Score).ThenBy(c => c.RelativePath, StringComparer.OrdinalIgnoreCase)
                .ThenBy(c => c.RelativePath, StringComparer.Ordinal).Take(64).ToList().AsReadOnly(),
            directories, examined, clock.Elapsed, limited);
    }

    static void DiscoverZipEntries(
        string root, string zipPath, List<GameDataTableCandidate> found, ref int examined,
        Stopwatch clock, TimeSpan budget, CancellationToken token)
    {
        try
        {
            SavePaths.CheckLinks(zipPath);
            using var fs = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (fs.Length > GameDataTableParser.MaximumZipArchiveBytes) return;
            using var archive = new ZipArchive(fs, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > ArchiveEntryPolicy.MaximumEntries) return;
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var duplicates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rankedEntries = new List<(ZipArchiveEntry Entry, double PathScore)>();
            foreach (var ze in archive.Entries)
            {
                if (token.IsCancellationRequested || clock.Elapsed >= budget) return;
                string full = ze.FullName;
                if (!names.Add(full)) duplicates.Add(full);
                if (ze.Length<=16 || !ArchiveEntryPolicy.Readable(ze,GameDataTableParser.MaximumBytes)) continue;
                string ext = Path.GetExtension(full);
                if (!Extensions.Contains(ext)) continue;
                string fileName = Path.GetFileName(full);
                if (IsDocumentation(fileName) || IsEngineManifest(fileName) || IsNonGameplayTable(fileName) || IsNoisyZipEntryPath(full))
                    continue;
                double pScore = GameplayPathBonus(full);
                if (pScore < 0) continue;
                rankedEntries.Add((ze, pScore));
            }
            if (rankedEntries.Count == 0) return;

            string relZip = Path.GetRelativePath(root, zipPath);
            // Open and parse only the top 24 highest-value gameplay tables so discovery stays responsive.
            var topEntries = rankedEntries.Where(x=>!duplicates.Contains(x.Entry.FullName))
                .OrderByDescending(x => x.PathScore)
                .ThenBy(x => x.Entry.FullName.Count(c => c == '/'))
                .ThenBy(x => x.Entry.FullName, StringComparer.OrdinalIgnoreCase)
                .Take(24);
            DateTime zipWriteUtc = File.GetLastWriteTimeUtc(zipPath);
            foreach (var (ze, pathScore) in topEntries)
            {
                if (token.IsCancellationRequested || clock.Elapsed >= budget) break;
                examined++;
                try
                {
                    byte[] bytes = ArchiveEntryPolicy.Read(ze,GameDataTableParser.MaximumBytes);
                    string entryNorm = ze.FullName.Replace('\\', '/');
                    string virtualPath = zipPath + GameDataTableParser.ZipEntrySeparator + entryNorm;
                    var snap = new SaveFileSnapshot(bytes, zipWriteUtc, SaveFileSnapshot.Hash(bytes));
                    var doc = GameDataTableParser.Parse(virtualPath, snap);
                    int numeric = doc.Records.Sum(r => r.Fields.Count(f => f.IsNumeric));
                    if (numeric == 0 || (doc.Records.Count == 1 && doc.FieldCount < 2)) continue;
                    double density = numeric / (double)Math.Max(1, doc.FieldCount);
                    double score = Math.Min(doc.Records.Count, 40) + density * 25 + pathScore;
                    found.Add(new(virtualPath, $"{relZip}::{entryNorm}", doc.Format, doc.FormatLabel,
                        doc.EncodingName, doc.Records.Count, doc.FieldCount, score));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException or ArgumentException) { }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or NotSupportedException) { }
    }

    static bool IsNonGameplayArchive(string name)
    {
        string low = name.ToLowerInvariant();
        return low.Contains("crash", StringComparison.Ordinal) || low.Contains("log", StringComparison.Ordinal)
            || low.Contains("backup", StringComparison.Ordinal) || low.Contains("lang", StringComparison.Ordinal)
            || low.Contains("locale", StringComparison.Ordinal) || low.Contains("audio", StringComparison.Ordinal)
            || low.Contains("video", StringComparison.Ordinal) || low.Contains("movie", StringComparison.Ordinal);
    }

    static bool IsNonGameplayTable(string name)
    {
        string low = name.ToLowerInvariant();
        return low is "gfx_presets.json" or "graphics_presets.json" or "censorship.json" or "profanity.json"
            or "settings.json" or "settingslocal.json" or "video_settings.json" or "audio_settings.json"
            || low.Contains("_sounds.", StringComparison.Ordinal) || low.Contains("_music", StringComparison.Ordinal)
            || low.StartsWith("test_", StringComparison.Ordinal) || low.Contains("sound_config", StringComparison.Ordinal);
    }

    static bool IsNoisyZipEntryPath(string entryPath)
    {
        string low = entryPath.ToLowerInvariant();
        return low.StartsWith("lang/", StringComparison.Ordinal) || low.Contains("/lang/", StringComparison.Ordinal)
            || low.Contains("localization/", StringComparison.Ordinal) || low.Contains("dialogs/", StringComparison.Ordinal)
            || low.Contains("dialog/", StringComparison.Ordinal) || low.Contains("arenas/", StringComparison.Ordinal)
            || low.Contains("generator/", StringComparison.Ordinal) || low.Contains("campaigns/", StringComparison.Ordinal)
            || low.Contains("guides/", StringComparison.Ordinal) || low.Contains("biomes_", StringComparison.Ordinal)
            || low.Contains("clips_", StringComparison.Ordinal) || low.Contains("squads/", StringComparison.Ordinal)
            || low.Contains("objects_logic/", StringComparison.Ordinal) || low.Contains("ai_world/", StringComparison.Ordinal)
            || low.Contains("attack_patterns/", StringComparison.Ordinal) || low.Contains("map_schemas/", StringComparison.Ordinal);
    }

    static double GameplayPathBonus(string relPath)
    {
        string low = relPath.Replace('\\', '/').ToLowerInvariant();
        if (low.Contains("maps/", StringComparison.Ordinal) || low.Contains("map_templates/", StringComparison.Ordinal))
            return -10;
        double bonus = 0;
        if (low.Contains("difficult", StringComparison.Ordinal) || low.Contains("hero_stats", StringComparison.Ordinal)
            || low.Contains("balance", StringComparison.Ordinal) || low.Contains("economy", StringComparison.Ordinal))
            bonus += 90;
        else if (low.Contains("heroes/", StringComparison.Ordinal) || low.Contains("units/", StringComparison.Ordinal)
            || low.Contains("skills", StringComparison.Ordinal) || low.Contains("spells", StringComparison.Ordinal)
            || low.Contains("items", StringComparison.Ordinal) || low.Contains("artifacts", StringComparison.Ordinal)
            || low.Contains("weapons", StringComparison.Ordinal) || low.Contains("armor", StringComparison.Ordinal)
            || low.Contains("resources", StringComparison.Ordinal) || low.Contains("buildings", StringComparison.Ordinal))
            bonus += 65;
        else if (low.StartsWith("db/", StringComparison.Ordinal) || low.Contains("/db/", StringComparison.Ordinal)
            || low.Contains("config", StringComparison.Ordinal) || low.Contains("data", StringComparison.Ordinal))
            bonus += 35;
        // Prefer concise top-level DB summary files (e.g. DB/difficulties.json, DB/hero_stats_limits.json)
        if (low.StartsWith("db/", StringComparison.Ordinal) && low.Count(c => c == '/') == 1)
            bonus += 25;
        return bonus;
    }

    static readonly HashSet<string> EngineManifestNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json", "UnitySubsystemsManifest.json",
        "boot.config", "app.info", "catalog.json", "link.xml", "Steamworks.NET.txt",
        "steam_appid.txt", "ThirdPartyNotices.txt"
    };

    static bool IsEngineManifest(string name) =>
        EngineManifestNames.Contains(name)
        || name.EndsWith(".deps.json", StringComparison.OrdinalIgnoreCase)
        || name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase);

    static bool IsDocumentation(string name)
    {
        string stem = Path.GetFileNameWithoutExtension(name).Replace(" ", "", StringComparison.Ordinal)
            .Replace("_", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).ToLowerInvariant();
        return stem.StartsWith("readme", StringComparison.Ordinal) || stem.StartsWith("license", StringComparison.Ordinal)
            || stem.StartsWith("licence", StringComparison.Ordinal) || stem.StartsWith("copyright", StringComparison.Ordinal)
            || stem.Contains("说明", StringComparison.Ordinal) || stem.Contains("說明", StringComparison.Ordinal);
    }

    static bool Sniff(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        byte[] bytes = new byte[(int)Math.Min(file.Length, 8192)]; file.ReadExactly(bytes);
        // A short probe may end inside a multibyte character; trim at most its maximum width.
        for (int trim = 0; trim <= 4 && trim < bytes.Length; trim++)
        {
            try
            {
                string text = TableText.Decode(trim == 0 ? bytes : bytes[..^trim]).Value;
                var start = text.AsSpan().TrimStart();
                return !start.IsEmpty && start[0] is '{' or '[' or '<'
                    || Path.GetExtension(path).ToLowerInvariant() is ".yaml" or ".yml" or ".toml"
                    || start.Count('=') >= 2 || text.AsSpan().ContainsAny('\t', ',', '|');
            }
            catch (ArgumentException) { }
            catch (InvalidDataException) { }
        }
        return false;
    }
}
