using System.Diagnostics;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

public static partial class SaveFileLocator
{
    static readonly HashSet<string> InstallExclusions = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "binaries", "engine", "assets", "logs", "cache", "node_modules", "runtimes", "temp", "crashdumps",
          "il2cpp_data", "managed", "plugins", "unitysubsystems", "analytics" };
    static readonly HashSet<string> InstallOnlyExclusions = new(StringComparer.OrdinalIgnoreCase)
        { "streamingassets", "addressables", "aa",
          "tools_modding", "mod_tools", "modding", "tools", "sdk", "licenses", "licences", "schemas",
          "thirdparty", "third_party", "redist", "_commonredist", "redistributables",
          "translations", "locale", "locales", "fmod", "wwise", "audio", "sound", "sounds",
          "video", "movies", "fonts", "crashes", "mods" };
    static readonly string[] InstallNonSaveDirPrefixes =
    [
        "audio", "sound", "wwise", "fmod", "movie", "video", "licence", "license"
    ];
    static readonly HashSet<string> EngineBuildMetadataFiles = new(StringComparer.OrdinalIgnoreCase)
    {
        "ScriptingAssemblies.json", "RuntimeInitializeOnLoads.json", "UnitySubsystemsManifest.json",
        "boot.config", "app.info", "link.xml", "catalog.json",
        "PluginInfo.xml", "PlatformInfo.xml", "ProjectInfo.xml", "SoundbanksInfo.xml",
        "Steamworks.NET.txt", "steam_appid.txt"
    };
    static readonly HashSet<string> CommonSaveExtensions = new(StringComparer.OrdinalIgnoreCase)
        { ".sav", ".save", ".rpgsave", ".rmmzsave", ".gvas", ".json", ".sqlite", ".sqlite3", ".s3db", ".db", ".b64", ".base64", ".gz", ".zlib", ".deflate", ".xml", ".dat", ".zst", ".zstd", ".lz4", ".flz", ".fastlz", ".6pk", ".cs",
        ".msgpack", ".mpack", ".mpk", ".bson", ".cbor", ".nbt", ".nrbf", ".variant",
        ".rxdata", ".rvdata", ".rvdata2", ".kv", ".kv1", ".vdf", ".gamestate", ".ck3", ".eu4", ".hoi4", ".v3",
        ".lua", ".bplist", ".toml", ".yaml", ".yml", ".csv", ".tsv", ".ser", ".serialized" };
    static readonly HashSet<string> BinarySubfolders = new(StringComparer.OrdinalIgnoreCase)
        { "bin", "binaries", "win64", "win32", "x64", "x86", "release", "shipping" };
    static readonly HashSet<string> SaveDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "save", "saves", "saved", "savedata", "savegames", "userdata", "profile", "profiles" };
    static readonly string[] NonSaveDatAssetPrefixes =
    [
        "mp3", "sound", "audio", "music", "bgm", "sfx", "voice", "midi", "wave", "wav",
        "video", "movie", "font", "icon", "cursor", "sprite", "tex", "texture", "shader",
        "locale", "lang", "unins", "setup", "crash", "cache", "license", "readme"
    ];
    static readonly HashSet<string> NonSaveCustomExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".dll", ".ocx", ".sys", ".drv", ".com", ".bat", ".cmd", ".ps1", ".vbs", ".msi",
        ".cab", ".rar", ".7z", ".tar", ".iso", ".avi", ".mp4", ".mkv", ".wmv", ".mpg", ".mpeg",
        ".mov", ".mp3", ".wav", ".ogg", ".flac", ".mid", ".midi", ".wma", ".bmp", ".png", ".jpg",
        ".jpeg", ".gif", ".ico", ".cur", ".ani", ".tga", ".dds", ".ttf", ".otf", ".fon", ".fnt",
        ".txt", ".rtf", ".doc", ".docx", ".pdf", ".hlp", ".chm", ".log", ".bak", ".tmp", ".lnk",
        ".url", ".pdb", ".lib", ".obj", ".map", ".eex", ".config", ".xml", ".ini", ".cfg"
    };
    static readonly Regex NumberedSaveSlotStemRegex = new(
        @"^(?:sv|sav|save|slot|auto|quick|quicksave|autosave|profile)[_-]?\d{1,3}[a-z0-9_-]{0,4}$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    const FileAttributes SkipAttributes = FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint;

    static readonly string[] ExeSuffixesToStrip =
    [
        "-win64-shipping", "-win32-shipping", "_win64_shipping", "_win32_shipping",
        "-shipping", "_shipping", "-win64", "_win64", "-win32", "_win32", "-x64", "_x64", "-x86", "_x86"
    ];

    static string StripExeBuildSuffix(string stem)
    {
        string current = stem.Trim();
        foreach (string suffix in ExeSuffixesToStrip)
        {
            if (current.Length > suffix.Length + 2 && current.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                current = current[..^suffix.Length].TrimEnd('-', '_', ' ');
                break;
            }
        }
        return current;
    }

    static readonly HashSet<string> MediaDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "audio", "sound", "sounds", "music", "voices", "movies", "video", "textures", "fonts" };

    static bool IsLikelyNonSaveRootAsset(string fileName, string extension, bool inPreferredSaveDir, bool inMediaDir)
    {
        if (inPreferredSaveDir || !extension.Equals(".dat", StringComparison.OrdinalIgnoreCase))
            return false;
        if (inMediaDir) return true;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(stem)) return false;
        string low = stem.ToLowerInvariant();
        foreach (string prefix in NonSaveDatAssetPrefixes)
        {
            if (low.Equals(prefix, StringComparison.Ordinal)
                || low.StartsWith(prefix, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    internal static bool LooksLikeNumberedSaveSlotFile(string fileName, string extension)
    {
        if (extension.Length is < 3 or > 7 || NonSaveCustomExtensions.Contains(extension))
            return false;
        for (int i = 1; i < extension.Length; i++)
        {
            char c = extension[i];
            if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9')))
                return false;
        }
        string stem = Path.GetFileNameWithoutExtension(fileName);
        return stem.Length is >= 3 and <= 32 && NumberedSaveSlotStemRegex.IsMatch(stem);
    }

    public static IReadOnlyList<string> FindForExecutable(string executablePath, string? processName = null,
        CancellationToken cancellationToken = default, string? steamInstallRoot = null) =>
        FindForExecutable(executablePath, processName, cancellationToken, steamInstallRoot, Environment.GetFolderPath);

    internal static IReadOnlyList<string> FindForExecutable(string executablePath, string? processName,
        CancellationToken cancellationToken, string? steamInstallRoot, Func<Environment.SpecialFolder, string> folderPath)
    {
        var clock = Stopwatch.StartNew();
        int entries = 0, directories = 0;
        bool WithinBudget()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return entries < MaximumEntries && directories < MaximumDirectories && clock.ElapsedMilliseconds < 1500;
        }
        if (!WithinBudget() || !Path.IsPathFullyQualified(executablePath)) return [];
        string exe = SavePaths.Normalize(executablePath);
        SavePaths.CheckLinks(exe);
        string? install = Path.GetDirectoryName(exe);
        if (!File.Exists(exe) || install == null || Directory.GetParent(install) == null
            || (File.GetAttributes(exe) & SkipAttributes) != 0 || !SafeDirectory(install)) return [];
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var found = new Dictionary<string, (int Scope, int Ext, DateTime Time, int Rank)>(comparer);
        var visited = new HashSet<string>(comparer);
        var exeStem = Path.GetFileNameWithoutExtension(exe);
        var strippedExe = StripExeBuildSuffix(exeStem);
        var nameCandidates = new List<string> { Path.GetFileName(install), exeStem, strippedExe, processName ?? "" };
        if (!string.IsNullOrWhiteSpace(processName))
            nameCandidates.Add(StripExeBuildSuffix(processName));
        // Recover the real Steam game folder name even for deeply nested executables (e.g. steamapps\common\<Game>\sub\work\bin\x64\*.exe).
        if (SteamSaveRoots.TryExtractSteamInstallContext(exe, out _, out string steamInstallDir, out _))
            nameCandidates.Add(steamInstallDir);
        // When executables live under bin/ or Binaries/Win64/, walk up to recover the actual game folder name.
        string? walkDir = install;
        for (int up = 0; up < 3 && walkDir != null && BinarySubfolders.Contains(Path.GetFileName(walkDir)); up++)
        {
            walkDir = Directory.GetParent(walkDir)?.FullName;
            if (!string.IsNullOrEmpty(walkDir))
                nameCandidates.Add(Path.GetFileName(walkDir));
        }
        string[] names = nameCandidates
            .Where(s => s.Length >= 2 && SteamSaveRoots.IsLeafName(s) && !BinarySubfolders.Contains(s))
            .Distinct(comparer).ToArray();

        void Search(string root, bool installation, int maxDepth = 3)
        {
            var pending = new PriorityQueue<(string Path, int Depth, bool Preferred, bool Media), int>();
            string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(root));
            pending.Enqueue((root, 0, SaveDirectories.Contains(rootName), MediaDirectories.Contains(rootName)), 1);
            // Open conventional save folders before walking a large installation root with thousands of loose assets.
            if (installation)
                foreach (string name in SaveDirectories)
                    pending.Enqueue((Path.Combine(root, name), 1, true, false), 0);
            while (WithinBudget() && pending.TryDequeue(out var item, out _))
            {
                if (!visited.Add(item.Path) || !SafeDirectory(item.Path)) continue;
                directories++;
                try
                {
                    foreach (var entry in Entries(item.Path))
                    {
                        if (!WithinBudget()) return;
                        entries++;
                        string child = entry.Path;
                        string name = Path.GetFileName(child);
                        if (SkipName(name)) continue;
                        var attributes = entry.Attributes;
                        if ((attributes & SkipAttributes) != 0) continue;
                        if ((attributes & FileAttributes.Directory) != 0)
                        {
                            if (installation && !item.Preferred && (InstallOnlyExclusions.Contains(name)
                                || InstallNonSaveDirPrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase))))
                                continue;
                            bool preferred = item.Preferred || SaveDirectories.Contains(name)
                                || name.StartsWith("Save", StringComparison.OrdinalIgnoreCase)
                                || name.StartsWith("Slot", StringComparison.OrdinalIgnoreCase)
                                || name.StartsWith("campaign", StringComparison.OrdinalIgnoreCase);
                            if (item.Depth < maxDepth)
                                pending.Enqueue((child, item.Depth + 1, preferred, item.Media || MediaDirectories.Contains(name)), preferred ? 0 : item.Depth + 2);
                            continue;
                        }
                        string extension = Path.GetExtension(name);
                        bool saveLikeExt = IsSaveLikeExtension(extension);
                        bool knownExt = Extensions.Contains(extension) || saveLikeExt;
                        bool numberedSlot = !knownExt && (item.Depth <= 1 || item.Preferred) && LooksLikeNumberedSaveSlotFile(name, extension);
                        if (!knownExt && !numberedSlot) continue;
                        // Avoid treating Unity/engine build metadata JSONs, C# source files, or audio/media/font .dat assets inside game install roots as saves
                        if (installation && !item.Preferred && EngineBuildMetadataFiles.Contains(name))
                            continue;
                        if (installation && extension.Equals(".cs", StringComparison.OrdinalIgnoreCase) && !item.Preferred)
                            continue;
                        if (installation && IsLikelyNonSaveRootAsset(name, extension, item.Preferred, item.Media))
                            continue;
                        long childLen = entry.Length;
                        if (childLen > SaveFormatDetector.MaximumBytes || (numberedSlot && childLen < 64)) continue;
                        found.TryAdd(child, (installation ? item.Preferred ? 0 : 1 : 2,
                            (CommonSaveExtensions.Contains(extension) || saveLikeExt || numberedSlot) ? 0 : 1, entry.Written, SlotRank(child, childLen)));
                    }
                }
                catch (Exception ex) when (LocalLookupError(ex)) { }
            }
        }

        Search(install, true);
        // Check Steam Cloud saves (<SteamRoot>\userdata\<accountId>\<matchedAppId>\remote|local + remotecache.vdf) scoped strictly to the connected game.
        if (WithinBudget())
        {
            foreach (string cloudRoot in SteamSaveRoots.FindCloudRootsForExecutable(exe, names, steamInstallRoot, WithinBudget))
            {
                if (!WithinBudget()) break;
                Search(cloudRoot, installation: false, maxDepth: 6);
            }
        }
        // Cocos2d-x / Cocos Creator Windows writable path: %LOCALAPPDATA%\<exeStem>\(jsb.sqlite | UserDefault.xml)
        string localAppDataDir = folderPath(Environment.SpecialFolder.LocalApplicationData);
        if (WithinBudget() && localAppDataDir.Length > 0 && SteamSaveRoots.IsLeafName(exeStem))
        {
            string cocosDir = Path.Combine(localAppDataDir, exeStem);
            if (SafeDirectory(cocosDir))
                Search(cocosDir, false, maxDepth: 2);
        }
        // Epic Games, GOG Galaxy & Xbox Game Pass (WGS/PGS read-only) scoped to matched game names.
        if (WithinBudget() && steamInstallRoot == null && names.Length > 0)
        {
            foreach (string extraRoot in MultiPlatformSaveRoots.FindEpicInstallSaveRoots(names, WithinBudget)
                .Concat(MultiPlatformSaveRoots.FindGogInstallSaveRoots(names, WithinBudget))
                .Concat(MultiPlatformSaveRoots.FindXboxGamePassSaveRoots(names, folderPath, WithinBudget)))
            {
                if (!WithinBudget()) break;
                Search(extraRoot, installation: false, maxDepth: 4);
            }
        }
        // Unity Mono/IL2CPP builds ship <ExeStem>_Data\app.info containing the exact CompanyName\nProductName
        // used for Application.persistentDataPath (%USERPROFILE%\AppData\LocalLow\<Company>\<Product>).
        string profileRoot = folderPath(Environment.SpecialFolder.UserProfile);
        if (profileRoot.Length > 0 && TryReadUnityAppInfo(install, exeStem, out string unityCompany, out string unityProduct))
        {
            string localLow = Path.Combine(profileRoot, "AppData", "LocalLow");
            string unityPersistent = Path.Combine(localLow, unityCompany, unityProduct);
            if (WithinBudget())
                Search(unityPersistent, false, maxDepth: 8);
        }
        // GameMaker data.win GEN8 stores the exact %LocalAppData%\<FileName> save folder name (often with underscores).
        string normLocalAppData = localAppDataDir.Length > 0
            ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(localAppDataDir))
            : "";
        if (normLocalAppData.Length > 0 && GameMakerDataWinInspector.TryInspect(executablePath, extractSymbols: false) is { SaveFolderHints.Count: > 0 } gmInfo)
        {
            foreach (string hint in gmInfo.SaveFolderHints)
            {
                if (!WithinBudget()) break;
                if (!SteamSaveRoots.IsLeafName(hint)) continue;
                string combined;
                try { combined = Path.GetFullPath(Path.Combine(normLocalAppData, hint)); }
                catch (Exception ex) when (LocalLookupError(ex)) { continue; }
                string? parent = Path.GetDirectoryName(combined);
                if (parent == null || !string.Equals(Path.TrimEndingDirectorySeparator(parent), normLocalAppData, StringComparison.OrdinalIgnoreCase))
                    continue;
                Search(combined, false);
            }
        }
        foreach (string term in names)
        {
            if (!WithinBudget()) break;
            foreach (string common in CommonRoots(term, folderPath))
            {
                if (!WithinBudget()) break;
                if (Path.GetFileName(common).Equals(term, StringComparison.OrdinalIgnoreCase)) Search(common, false);
                else Search(Path.Combine(common, term), false);
            }
            if (WithinBudget())
                foreach (string steam in SteamSaveRoots.Find(term, steamInstallRoot, WithinBudget))
                    Search(steam, false);
        }
        // Match Documents / My Games / Saved Games / OneDrive Documents / Godot app_userdata / LocalAppData folders
        // matching the game name (normalizing spaces, underscores, and hyphens so "The King is Watching" matches "The_king_is_watching_steam").
        string docsDir = folderPath(Environment.SpecialFolder.MyDocuments);
        string profileDir = folderPath(Environment.SpecialFolder.UserProfile);
        string roamingDir = folderPath(Environment.SpecialFolder.ApplicationData);
        string oneDriveDocs = profileDir.Length == 0 ? "" : Path.Combine(profileDir, "OneDrive", "Documents");
        string godotUserData = roamingDir.Length == 0 ? "" : Path.Combine(roamingDir, "Godot", "app_userdata");
        string renpyUserData = roamingDir.Length == 0 ? "" : Path.Combine(roamingDir, "RenPy");
        var normalizedNames = names
            .Select(GameMakerDataWinInspector.NormalizeFolderMatchKey)
            .Where(k => k.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        string localLowDir = profileDir.Length == 0 ? "" : Path.Combine(profileDir, "AppData", "LocalLow");
        foreach (string fuzzyRoot in new[]
        {
            localLowDir,
            localAppDataDir,
            roamingDir,
            renpyUserData,
            docsDir,
            docsDir.Length == 0 ? "" : Path.Combine(docsDir, "My Games"),
            oneDriveDocs,
            oneDriveDocs.Length == 0 ? "" : Path.Combine(oneDriveDocs, "My Games"),
            profileDir.Length == 0 ? "" : Path.Combine(profileDir, "Saved Games"),
            godotUserData
        })
        {
            if (!WithinBudget() || fuzzyRoot.Length == 0 || !Path.IsPathFullyQualified(fuzzyRoot) || !SafeDirectory(fuzzyRoot)) continue;
            int fuzzyDepth = string.Equals(fuzzyRoot, localLowDir, StringComparison.OrdinalIgnoreCase) ? 5 : 3;
            try
            {
                foreach (string childDir in Directory.EnumerateDirectories(fuzzyRoot))
                {
                    if (!WithinBudget()) break;
                    string childName = Path.GetFileName(childDir);
                    if (SkipName(childName) || !SafeDirectory(childDir)) continue;
                    string childNorm = GameMakerDataWinInspector.NormalizeFolderMatchKey(childName);
                    if (names.Any(n => n.Length >= 4 && childName.Contains(n, StringComparison.OrdinalIgnoreCase))
                        || (childNorm.Length >= 4 && normalizedNames.Any(nk => childNorm.Contains(nk, StringComparison.Ordinal))))
                        Search(childDir, false, maxDepth: fuzzyDepth);
                }
            }
            catch (Exception ex) when (LocalLookupError(ex)) { }
        }
        // Some engines store saves one publisher directory below AppData. Only enter title-matched children.
        foreach (string common in new[] { folderPath(Environment.SpecialFolder.LocalApplicationData),
            folderPath(Environment.SpecialFolder.ApplicationData),
            Path.Combine(folderPath(Environment.SpecialFolder.UserProfile), "AppData", "LocalLow") })
        {
            if (!WithinBudget() || !Path.IsPathFullyQualified(common) || !SafeDirectory(common)) continue;
            try
            {
                foreach (string company in Directory.EnumerateDirectories(common))
                {
                    if (!WithinBudget()) break;
                    entries++;
                    if (SkipName(Path.GetFileName(company)) || !SafeDirectory(company)) continue;
                    foreach (string name in names)
                    {
                        if (!WithinBudget()) break;
                        Search(Path.Combine(company, name), false);
                    }
                }
            }
            catch (Exception ex) when (LocalLookupError(ex)) { }
        }
        return found.OrderBy(p => p.Value.Rank).ThenByDescending(p => p.Value.Time)
            .ThenBy(p => p.Value.Scope).ThenBy(p => p.Value.Ext)
            .ThenBy(p => p.Key, comparer).ThenBy(p => p.Key, StringComparer.Ordinal).Take(MaximumFiles).Select(p => p.Key).ToArray();
    }

    static bool TryReadUnityAppInfo(string installDir, string exeStem, out string company, out string product)
    {
        company = "";
        product = "";
        try
        {
            string appInfoPath = Path.Combine(installDir, exeStem + "_Data", "app.info");
            if (!File.Exists(appInfoPath)) return false;
            var fi = new FileInfo(appInfoPath);
            if (fi.Length is <= 0 or > 4096) return false;
            var lines = File.ReadAllLines(appInfoPath)
                .Select(static l => l.Trim())
                .Where(static l => l.Length > 0)
                .Take(2)
                .ToArray();
            if (lines.Length < 2) return false;
            if (!SteamSaveRoots.IsLeafName(lines[0]) || !SteamSaveRoots.IsLeafName(lines[1]))
                return false;
            company = lines[0];
            product = lines[1];
            return true;
        }
        catch (Exception ex) when (LocalLookupError(ex))
        {
            return false;
        }
    }

    static bool SkipName(string name) => name.StartsWith('.') || InstallExclusions.Contains(name)
        || (Excluded.Contains(name) && !name.Equals("userdata", StringComparison.OrdinalIgnoreCase)) || SavePaths.IsProtectedName(name);

    static bool SafeDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return false;
            SavePaths.CheckLinks(SavePaths.Normalize(path));
            return (File.GetAttributes(path) & SkipAttributes) == 0;
        }
        catch (Exception ex) when (LocalLookupError(ex)) { return false; }
    }

    static bool LocalLookupError(Exception ex) => ex is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;
}
