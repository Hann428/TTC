using System.Text;
using Microsoft.Win32;

namespace CheatL.Core.SaveFiles;

// Installation manifests for manual title lookup, plus app-scoped Steam Cloud root lookup for a connected executable.
internal static class SteamSaveRoots
{
    const int MaximumLibraries = 16;
    const int MaximumManifests = 256;
    const int MaximumAccounts = 16;
    const int MaximumMatchedApps = 4;
    const int MaximumFileBytes = 64 * 1024;
    static readonly UTF8Encoding Utf8 = new(false, true);
    static readonly string[] SaveDirectories = ["Saves", "Save", "SaveGames", "SaveData", Path.Combine("Saved", "SaveGames")];
    sealed record Value(string? Text, Dictionary<string, Value>? Children);

    /// <summary>
    /// Extracts &lt;libraryRoot&gt;, &lt;installDir&gt;, and &lt;libraryRoot&gt;\steamapps\common\&lt;installDir&gt;
    /// when a file or directory lies anywhere inside a Steam library's steamapps/common tree
    /// (including deeply nested binary subfolders such as ph_ft/work/bin/x64).
    /// </summary>
    internal static bool TryExtractSteamInstallContext(
        string path,
        out string libraryRoot,
        out string installDir,
        out string installFolder)
    {
        libraryRoot = "";
        installDir = "";
        installFolder = "";
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path))
            return false;
        string normalized;
        try { normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path)); }
        catch (Exception error) when (IsLocalReadError(error)) { return false; }

        string? current = File.Exists(normalized) ? Path.GetDirectoryName(normalized) : normalized;
        for (int depth = 0; depth < 12 && !string.IsNullOrEmpty(current); depth++)
        {
            string? commonDir = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(commonDir)) break;
            if (Path.GetFileName(commonDir).Equals("common", StringComparison.OrdinalIgnoreCase))
            {
                string? appsDir = Path.GetDirectoryName(commonDir);
                if (!string.IsNullOrEmpty(appsDir)
                    && Path.GetFileName(appsDir).Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                {
                    string? lib = Path.GetDirectoryName(appsDir);
                    string folder = Path.GetFileName(current);
                    if (!string.IsNullOrEmpty(lib)
                        && !lib.Equals(Path.GetPathRoot(lib), SavePaths.Comparison)
                        && IsLeafName(folder))
                    {
                        libraryRoot = Path.TrimEndingDirectorySeparator(lib);
                        installDir = folder;
                        installFolder = Path.TrimEndingDirectorySeparator(current);
                        return true;
                    }
                }
            }
            current = commonDir;
        }
        return false;
    }

    /// <summary>
    /// Resolves Steam Cloud save roots (&lt;SteamRoot&gt;\userdata\&lt;accountId&gt;\&lt;appId&gt;\remote|local)
    /// strictly scoped to the AppID(s) matched by the connected game executable.
    /// </summary>
    internal static string[] FindCloudRootsForExecutable(
        string executablePath,
        IReadOnlyList<string> terms,
        string? explicitRoot,
        Func<bool> keepReading)
    {
        if (!keepReading()) return [];
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        bool hasSteamCtx = TryExtractSteamInstallContext(executablePath, out string exeLibrary, out string exeInstallDir, out _);

        var clientCandidates = new List<string>();
        var seenClients = new HashSet<string>(comparer);
        void AddClient(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate) || !keepReading() || clientCandidates.Count >= MaximumLibraries) return;
            try
            {
                if (!Path.IsPathFullyQualified(candidate)) return;
                string local = Path.TrimEndingDirectorySeparator(CheckedLocalPath(candidate));
                if (!local.Equals(Path.GetPathRoot(local), SavePaths.Comparison) && seenClients.Add(local))
                    clientCandidates.Add(local);
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }

        if (explicitRoot != null) AddClient(explicitRoot);
        if (hasSteamCtx) AddClient(exeLibrary);
        if (explicitRoot == null) AddClient(WindowsClientRoot());
        if (clientCandidates.Count == 0) return [];

        var libraries = new List<string>();
        var seenLibraries = new HashSet<string>(comparer);
        void AddLibrary(string candidate)
        {
            if (!keepReading() || libraries.Count >= MaximumLibraries) return;
            try
            {
                if (!Path.IsPathFullyQualified(candidate)) return;
                string local = Path.TrimEndingDirectorySeparator(CheckedLocalPath(candidate));
                if (!local.Equals(Path.GetPathRoot(local), SavePaths.Comparison) && seenLibraries.Add(local))
                    libraries.Add(local);
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }

        foreach (string client in clientCandidates)
        {
            AddLibrary(client);
            var folderFile = Read(Path.Combine(client, "steamapps", "libraryfolders.vdf"), keepReading);
            if (folderFile?.GetValueOrDefault("libraryfolders")?.Children is { } folderEntries)
            {
                foreach (var entry in folderEntries)
                {
                    if (!keepReading() || libraries.Count >= MaximumLibraries) break;
                    if (entry.Key.Length is < 1 or > 4 || !entry.Key.All(char.IsAsciiDigit)) continue;
                    string? path = entry.Value.Text ?? entry.Value.Children?.GetValueOrDefault("path")?.Text;
                    if (path != null) AddLibrary(path);
                }
            }
        }

        var exactAppIds = new List<string>();
        var fallbackAppIds = new List<string>();
        var termTokens = terms
            .Select(SearchToken)
            .Where(t => t.Length >= 4)
            .Distinct(StringComparer.Ordinal)
            .ToArray();
        var rawTerms = terms
            .Where(t => t.Length is >= 1 and <= 10 && t.All(char.IsAsciiDigit))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        int visited = 0;
        foreach (string library in libraries)
        {
            if (!keepReading() || visited >= MaximumManifests) break;
            string apps = Path.Combine(library, "steamapps");
            try
            {
                SavePaths.CheckLinks(apps);
                if (!Directory.Exists(apps)) continue;
                foreach (string manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                {
                    if (!keepReading() || ++visited > MaximumManifests) break;
                    string stem = Path.GetFileNameWithoutExtension(manifest);
                    if (!stem.StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase)) continue;
                    string manifestId = stem["appmanifest_".Length..];
                    if (manifestId.Length is < 1 or > 10 || !manifestId.All(char.IsAsciiDigit)) continue;
                    var app = Read(manifest, keepReading)?.GetValueOrDefault("AppState")?.Children;
                    if (app == null || app.GetValueOrDefault("appid")?.Text != manifestId
                        || app.GetValueOrDefault("installdir")?.Text is not { } folder || !IsLeafName(folder)) continue;

                    if (hasSteamCtx && folder.Equals(exeInstallDir, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!exactAppIds.Contains(manifestId, StringComparer.Ordinal))
                            exactAppIds.Add(manifestId);
                        continue;
                    }

                    if (exactAppIds.Count == 0 && fallbackAppIds.Count < MaximumMatchedApps)
                    {
                        string folderTok = SearchToken(folder);
                        string titleTok = SearchToken(app.GetValueOrDefault("name")?.Text ?? "");
                        bool matched = rawTerms.Contains(manifestId, StringComparer.Ordinal)
                            || termTokens.Any(tok =>
                                tok.Equals(folderTok, StringComparison.Ordinal)
                                || tok.Equals(titleTok, StringComparison.Ordinal));
                        if (matched && !fallbackAppIds.Contains(manifestId, StringComparer.Ordinal))
                            fallbackAppIds.Add(manifestId);
                    }
                }
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }

        var matchedAppIds = (exactAppIds.Count > 0 ? exactAppIds : fallbackAppIds)
            .Take(MaximumMatchedApps)
            .ToArray();
        if (matchedAppIds.Length == 0) return [];

        var cloudRoots = new List<string>();
        var seenRoots = new HashSet<string>(comparer);
        foreach (string client in clientCandidates)
        {
            if (!keepReading() || cloudRoots.Count >= 32) break;
            string userDataDir = Path.GetFullPath(Path.Combine(client, "userdata"));
            try
            {
                SavePaths.CheckLinks(userDataDir);
                if (!Directory.Exists(userDataDir)) continue;
                int accounts = 0;
                foreach (string accountDir in Directory.EnumerateDirectories(userDataDir))
                {
                    if (!keepReading() || ++accounts > MaximumAccounts || cloudRoots.Count >= 32) break;
                    string accountName = Path.GetFileName(accountDir);
                    if (accountName.Length is < 1 or > 12 || !accountName.All(char.IsAsciiDigit)) continue;
                    try
                    {
                        string safeAccount = Path.GetFullPath(accountDir);
                        SavePaths.CheckLinks(safeAccount);
                        foreach (string appId in matchedAppIds)
                        {
                            if (!keepReading() || cloudRoots.Count >= 32) break;
                            if (appId is "7" or "760") continue;
                            string appDir = Path.GetFullPath(Path.Combine(safeAccount, appId));
                            SavePaths.CheckLinks(appDir);
                            if (!Directory.Exists(appDir)) continue;
                            foreach (string sub in new[] { "remote", "local" })
                            {
                                string subDir = Path.Combine(appDir, sub);
                                try
                                {
                                    string safeSub = CheckedLocalPath(subDir);
                                    if (Directory.Exists(safeSub) && seenRoots.Add(safeSub))
                                        cloudRoots.Add(safeSub);
                                }
                                catch (Exception error) when (IsLocalReadError(error)) { }
                            }
                            // Also resolve non-remote Steam Cloud directories declared in remotecache.vdf (Documents, LocalLow, Saved Games, etc.)
                            string? installDirForVdf = hasSteamCtx ? Path.Combine(exeLibrary, "steamapps", "common", exeInstallDir) : null;
                            foreach (string vdfRoot in MultiPlatformSaveRoots.ResolveSteamRemoteCacheDirectories(appDir, installDirForVdf, keepReading: keepReading))
                            {
                                if (cloudRoots.Count >= 32) break;
                                if (seenRoots.Add(vdfRoot))
                                    cloudRoots.Add(vdfRoot);
                            }
                        }
                    }
                    catch (Exception error) when (IsLocalReadError(error)) { }
                }
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }
        return cloudRoots.Take(32).ToArray();
    }

    internal static string[] Find(string term, string? explicitRoot, Func<bool> keepReading)
    {
        string token = SearchToken(term);
        if (token.Length < 2 || !keepReading()) return [];
        string? steam = explicitRoot ?? WindowsClientRoot();
        if (steam == null) return [];

        var libraries = new List<string>();
        var seen = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        AddLibrary(steam);
        if (libraries.Count == 0) return [];
        var folderFile = Read(Path.Combine(libraries[0], "steamapps", "libraryfolders.vdf"), keepReading);
        if (folderFile?.GetValueOrDefault("libraryfolders")?.Children is { } folderEntries)
            foreach (var entry in folderEntries)
            {
                if (!keepReading() || libraries.Count == MaximumLibraries) break;
                if (entry.Key.Length is < 1 or > 4 || !entry.Key.All(char.IsAsciiDigit)) continue;
                string? path = entry.Value.Text ?? entry.Value.Children?.GetValueOrDefault("path")?.Text;
                if (path != null) AddLibrary(path);
            }

        var roots = new List<string>();
        int visited = 0;
        foreach (string library in libraries)
        {
            if (!keepReading() || visited >= MaximumManifests) break;
            string apps = Path.Combine(library, "steamapps");
            try
            {
                SavePaths.CheckLinks(apps);
                foreach (string manifest in Directory.EnumerateFiles(apps, "appmanifest_*.acf", SearchOption.TopDirectoryOnly))
                {
                    if (!keepReading() || ++visited > MaximumManifests) break;
                    string stem = Path.GetFileNameWithoutExtension(manifest);
                    if (!stem.StartsWith("appmanifest_", StringComparison.OrdinalIgnoreCase)) continue;
                    string manifestId = stem["appmanifest_".Length..];
                    if (manifestId.Length is < 1 or > 10 || !manifestId.All(char.IsAsciiDigit)) continue;
                    var app = Read(manifest, keepReading)?.GetValueOrDefault("AppState")?.Children;
                    if (app == null || app.GetValueOrDefault("appid")?.Text != manifestId
                        || app.GetValueOrDefault("installdir")?.Text is not { } folder || !IsLeafName(folder)) continue;
                    string title = app.GetValueOrDefault("name")?.Text ?? "";
                    if (!SearchToken(folder).Contains(token, StringComparison.Ordinal)
                        && !SearchToken(title).Contains(token, StringComparison.Ordinal)
                        && !manifestId.Equals(term, StringComparison.Ordinal)) continue;
                    string installation = Path.Combine(apps, "common", folder);
                    foreach (string suffix in SaveDirectories)
                    {
                        if (!keepReading()) break;
                        string saveRoot = Path.Combine(installation, suffix);
                        try
                        {
                            if (Directory.Exists(CheckedLocalPath(saveRoot))) roots.Add(saveRoot);
                        }
                        catch (Exception error) when (IsLocalReadError(error)) { }
                    }
                }
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }
        return roots.Distinct(seen.Comparer).Take(32).ToArray();

        void AddLibrary(string candidate)
        {
            try
            {
                if (!keepReading() || !Path.IsPathFullyQualified(candidate)) return;
                string local = Path.TrimEndingDirectorySeparator(CheckedLocalPath(candidate));
                if (!local.Equals(Path.GetPathRoot(local), SavePaths.Comparison) && seen.Add(local)) libraries.Add(local);
            }
            catch (Exception error) when (IsLocalReadError(error)) { }
        }
    }

    internal static bool IsLeafName(string name) => name.Length is > 0 and <= 160
        && name is not ("." or "..") && name == name.Trim() && !name.EndsWith('.')
        && !name.Any(char.IsControl) && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0
        && !name.Contains('/') && !name.Contains('\\') && !name.Contains(':');

    static string CheckedLocalPath(string path)
    {
        string local = SavePaths.Normalize(path);
        SavePaths.CheckLinks(local);
        return local;
    }

    static bool IsLocalReadError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidDataException or ArgumentException or NotSupportedException or System.Security.SecurityException;

    static string SearchToken(string value) => new(value.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());

    static string? WindowsClientRoot()
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam", writable: false);
            if (key?.GetValue("SteamPath", null, RegistryValueOptions.DoNotExpandEnvironmentNames) is string path
                && path.Length is > 0 and <= 512) return path;
        }
        catch (Exception error) when (IsLocalReadError(error)) { }
        string programs = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        return programs.Length == 0 ? null : Path.Combine(programs, "Steam");
    }

    static Dictionary<string, Value>? Read(string path, Func<bool> keepReading)
    {
        try
        {
            if (!keepReading()) return null;
            // The library index is discovery metadata only. Never pass it to the save editor.
            string local;
            if (Path.GetFileName(path).Equals("libraryfolders.vdf", StringComparison.OrdinalIgnoreCase)
                && Path.GetFileName(Path.GetDirectoryName(path))?.Equals("steamapps", StringComparison.OrdinalIgnoreCase) == true)
            {
                local = Path.Combine(CheckedLocalPath(Path.GetDirectoryName(path)!), "libraryfolders.vdf");
                SavePaths.CheckLinks(local);
            }
            else local = CheckedLocalPath(path);
            using var file = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (file.Length is <= 0 or > MaximumFileBytes) return null;
            var buffer = new byte[(int)file.Length];
            file.ReadExactly(buffer);
            return file.Length == buffer.Length && keepReading() ? Parse(Utf8.GetString(buffer), keepReading) : null;
        }
        catch (Exception error) when (IsLocalReadError(error)) { return null; }
    }

    static Dictionary<string, Value> Parse(string text, Func<bool> keepReading)
    {
        int position = text.StartsWith('\uFEFF') ? 1 : 0, nodes = 0;
        return ReadObject(0);

        Dictionary<string, Value> ReadObject(int depth)
        {
            var values = new Dictionary<string, Value>(StringComparer.OrdinalIgnoreCase);
            while (true)
            {
                SkipSpace();
                if (position == text.Length && depth == 0) return values;
                if (position < text.Length && text[position] == '}' && depth > 0) { position++; return values; }
                if (++nodes > 6000 || !keepReading()) throw new InvalidDataException("Steam 清单超出读取预算。");
                string name = ReadQuoted();
                SkipSpace();
                Value value;
                if (position < text.Length && text[position] == '{')
                {
                    if (depth == 8) throw new InvalidDataException("Steam 清单层级超出读取预算。");
                    position++;
                    value = new(null, ReadObject(depth + 1));
                }
                else value = new(ReadQuoted(), null);
                if (!values.TryAdd(name, value)) throw new InvalidDataException("Steam 清单有重复键。");
            }
        }

        string ReadQuoted()
        {
            if (position >= text.Length || text[position++] != '"')
                throw new InvalidDataException("Steam 清单格式无效。");
            var value = new StringBuilder();
            while (position < text.Length)
            {
                char current = text[position++];
                if (current == '"') return value.ToString();
                if (current == '\\' && position < text.Length && text[position] is '\\' or '"')
                    current = text[position++];
                if (char.IsControl(current) || value.Length == 4096) break;
                value.Append(current);
            }
            throw new InvalidDataException("Steam 清单值超出边界。");
        }

        void SkipSpace()
        {
            while (position < text.Length)
            {
                if (char.IsWhiteSpace(text[position])) { position++; continue; }
                if (text[position] != '/' || position + 1 >= text.Length || text[position + 1] != '/') break;
                while (position < text.Length && text[position] != '\n') position++;
            }
        }
    }
}
