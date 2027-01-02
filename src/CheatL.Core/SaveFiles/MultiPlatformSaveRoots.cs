// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace CheatL.Core.SaveFiles;

public sealed record CloudSyncWarning(bool IsCloudManaged, string Platform, string Message);

public sealed record XboxWgsContainerEntry(
    string FriendlyName,
    string ContainerId,
    string ContainerDirectory,
    byte SyncStateCode,
    string SyncStateLabel,
    IReadOnlyList<string> BlobFiles);

public sealed record XboxWgsInspection(
    string IndexPath,
    int Version,
    string PackageHint,
    IReadOnlyList<XboxWgsContainerEntry> Containers);

public sealed record WholeDirectorySnapshotReceipt(
    string SourceDirectory,
    string SnapshotDirectory,
    string ManifestPath,
    int FileCount,
    long TotalBytes,
    DateTimeOffset CreatedUtc);

/// <summary>
/// License-clean, pure-local multi-platform save root discovery, Xbox Game Pass WGS/PGS read-only inspection,
/// Steam remotecache.vdf ERemoteStorageFileRoot resolution, cloud-sync rollback detection, and whole-directory snapshot backups.
/// Zero external manifests (never bundles CC BY-NC-SA PCGamingWiki lists) and strictly read-only on WGS containers.
/// </summary>
public static class MultiPlatformSaveRoots
{
    const int MaxManifestFiles = 256;
    const int MaxManifestBytes = 64 * 1024;
    const int MaxSnapshotFiles = 1000;
    const long MaxSnapshotBytes = 128L * 1024 * 1024;
    static readonly string[] SaveSubFolders = ["Saves", "Save", "SaveGames", "SaveData", Path.Combine("Saved", "SaveGames")];

    /// <summary>
    /// Detects whether a save path resides in a cloud-synced or dual-track directory where editing without pausing
    /// cloud sync or taking a directory snapshot risks silent rollback.
    /// </summary>
    public static CloudSyncWarning DetectCloudSyncRisk(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return new(false, "", "");
        string norm = filePath.Replace('/', '\\');
        if (norm.Contains(@"\userdata\", StringComparison.OrdinalIgnoreCase)
            && (norm.Contains(@"\remote\", StringComparison.OrdinalIgnoreCase)
                || norm.EndsWith(@"\remote", StringComparison.OrdinalIgnoreCase)))
        {
            return new(true, "Steam Cloud",
                "检测到 Steam Cloud 远程存档目录（userdata\\remote）：建议改前先做整目录快照，并在 Steam 属性中暂时关闭云同步，避免启动游戏时被云端旧档静默覆盖。");
        }
        if (norm.Contains(@"\SystemAppData\wgs\", StringComparison.OrdinalIgnoreCase)
            || norm.Contains(@"\XboxGames\GameSave\pgs\", StringComparison.OrdinalIgnoreCase))
        {
            return new(true, "Xbox Game Pass",
                "检测到 Xbox Game Pass 云容器目录（WGS / PGS）：容器索引包含云同步状态位，请勿直接覆盖散落 Blob 文件，建议仅只读查看或整目录备份导出。");
        }
        if (norm.Contains(@"\OneDrive\", StringComparison.OrdinalIgnoreCase))
        {
            return new(true, "OneDrive",
                "检测到 OneDrive 同步目录：建议改前暂停 OneDrive 同步或先创建整目录备份，防止版本冲突回滚。");
        }
        if (norm.Contains(@"\cloud\games\", StringComparison.OrdinalIgnoreCase))
        {
            return new(true, "双轨云副本",
                "检测到本地与云副本双轨目录（\\cloud\\games\\）：请核对游戏实际读取的是文档目录还是本地云目录，避免改错副本。");
        }
        return new(false, "", "");
    }

    /// <summary>
    /// Maps Windows Steam <c>ERemoteStorageFileRoot</c> integer IDs from <c>remotecache.vdf</c>
    /// (verified against Steamworks SDK documentation &amp; Grok Task 7).
    /// </summary>
    public static string? ResolveSteamRemoteStorageRoot(
        int rootId,
        string steamAppUserDataDir,
        string? gameInstallDir,
        Func<Environment.SpecialFolder, string>? folderPath = null)
    {
        folderPath ??= Environment.GetFolderPath;
        string docs = folderPath(Environment.SpecialFolder.MyDocuments);
        string profile = folderPath(Environment.SpecialFolder.UserProfile);
        string localApp = folderPath(Environment.SpecialFolder.LocalApplicationData);
        string roamingApp = folderPath(Environment.SpecialFolder.ApplicationData);
        string programData = folderPath(Environment.SpecialFolder.CommonApplicationData);
        return rootId switch
        {
            0 => Path.Combine(steamAppUserDataDir, "remote"),
            1 => string.IsNullOrWhiteSpace(gameInstallDir) ? null : gameInstallDir,
            2 => string.IsNullOrWhiteSpace(docs) ? null : docs,
            3 => string.IsNullOrWhiteSpace(localApp) ? null : localApp,
            4 => string.IsNullOrWhiteSpace(roamingApp) ? null : roamingApp,
            9 => string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "Saved Games"),
            10 => string.IsNullOrWhiteSpace(programData) ? null : programData,
            11 => string.IsNullOrWhiteSpace(docs) ? null : Path.Combine(docs, "My Games"),
            12 => string.IsNullOrWhiteSpace(profile) ? null : Path.Combine(profile, "AppData", "LocalLow"),
            18 => string.IsNullOrWhiteSpace(profile) ? null : profile,
            _ => null
        };
    }

    /// <summary>
    /// Parses <c>userdata/&lt;account&gt;/&lt;appId&gt;/remotecache.vdf</c> to recover non-<c>remote/</c>
    /// cloud-synced save directories (e.g., Documents, LocalLow, Saved Games) safely without trusting symlinks.
    /// </summary>
    public static IReadOnlyList<string> ResolveSteamRemoteCacheDirectories(
        string steamAppUserDataDir,
        string? gameInstallDir,
        Func<Environment.SpecialFolder, string>? folderPath = null,
        Func<bool>? keepReading = null)
    {
        keepReading ??= static () => true;
        if (!keepReading()) return [];
        string vdfPath = Path.Combine(steamAppUserDataDir, "remotecache.vdf");
        try
        {
            if (!File.Exists(vdfPath)) return [];
            // Discovery metadata only (never passed to the save editor): verify symlink safety directly without SavePaths.IsProtectedName rejection.
            string safeDir = Path.GetFullPath(steamAppUserDataDir);
            string safeVdf = Path.GetFullPath(vdfPath);
            SavePaths.CheckLinks(safeDir);
            SavePaths.CheckLinks(safeVdf);
            var fi = new FileInfo(safeVdf);
            if (fi.Length is <= 0 or > 512 * 1024) return [];
            string text = File.ReadAllText(safeVdf, Encoding.UTF8);
            var roots = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var results = new List<string>();
            int pos = text.StartsWith('\uFEFF') ? 1 : 0;

            void SkipWs()
            {
                while (pos < text.Length)
                {
                    if (char.IsWhiteSpace(text[pos])) { pos++; continue; }
                    if (text[pos] == '/' && pos + 1 < text.Length && text[pos + 1] == '/')
                    {
                        while (pos < text.Length && text[pos] != '\n') pos++;
                        continue;
                    }
                    break;
                }
            }

            bool TryReadQuoted(out string val)
            {
                val = "";
                SkipWs();
                if (pos >= text.Length || text[pos] != '"') return false;
                pos++;
                var sb = new StringBuilder();
                while (pos < text.Length)
                {
                    char c = text[pos++];
                    if (c == '"') { val = sb.ToString(); return true; }
                    if (c == '\\' && pos < text.Length) c = text[pos++];
                    if (sb.Length < 1024) sb.Append(c);
                }
                return false;
            }

            void SkipObject(int depth)
            {
                if (depth > 8) return;
                SkipWs();
                if (pos < text.Length && text[pos] == '{')
                {
                    pos++;
                    while (pos < text.Length && keepReading())
                    {
                        SkipWs();
                        if (pos >= text.Length) return;
                        if (text[pos] == '}') { pos++; return; }
                        if (!TryReadQuoted(out _)) return;
                        SkipWs();
                        if (pos < text.Length && text[pos] == '{') SkipObject(depth + 1);
                        else if (!TryReadQuoted(out _)) return;
                    }
                }
            }

            // Root VDF: "<appId>" { "<relPath>" { "root" "2" ... } }
            if (!TryReadQuoted(out _)) return [];
            SkipWs();
            if (pos >= text.Length || text[pos] != '{') return [];
            pos++;
            int scanned = 0;
            while (pos < text.Length && keepReading() && results.Count < 16 && ++scanned <= 1024)
            {
                SkipWs();
                if (pos >= text.Length || text[pos] == '}') break;
                if (!TryReadQuoted(out string entryKey)) break;
                SkipWs();
                if (pos >= text.Length) break;
                if (text[pos] != '{')
                {
                    if (!TryReadQuoted(out _)) break;
                    continue;
                }
                pos++;
                int rootId = -1;
                while (pos < text.Length && keepReading())
                {
                    SkipWs();
                    if (pos >= text.Length) break;
                    if (text[pos] == '}') { pos++; break; }
                    if (!TryReadQuoted(out string prop)) break;
                    SkipWs();
                    if (pos < text.Length && text[pos] == '{')
                    {
                        SkipObject(2);
                        continue;
                    }
                    if (!TryReadQuoted(out string propVal)) break;
                    if (prop.Equals("root", StringComparison.OrdinalIgnoreCase) && int.TryParse(propVal, out int parsedRoot))
                        rootId = parsedRoot;
                }

                if (rootId <= 0 || string.IsNullOrWhiteSpace(entryKey)) continue;
                string? baseRoot = ResolveSteamRemoteStorageRoot(rootId, steamAppUserDataDir, gameInstallDir, folderPath);
                if (string.IsNullOrWhiteSpace(baseRoot)) continue;
                string relNorm = entryKey.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
                if (relNorm.Contains("..", StringComparison.Ordinal) || Path.IsPathRooted(relNorm)) continue;
                string? relDir = Path.GetDirectoryName(relNorm);
                if (string.IsNullOrWhiteSpace(relDir)) continue; // Avoid dumping raw %Documents% root
                string fullDir;
                try { fullDir = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(Path.Combine(baseRoot, relDir))); }
                catch { continue; }
                string normBase;
                try { normBase = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(baseRoot)); }
                catch { continue; }
                if (!fullDir.StartsWith(normBase + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    SavePaths.CheckLinks(fullDir);
                    if (Directory.Exists(fullDir) && roots.Add(fullDir))
                        results.Add(fullDir);
                }
                catch { }
            }
            return results;
        }
        catch { return []; }
    }

    /// <summary>
    /// Reads Epic Games Launcher <c>Manifests\*.item</c> JSON files to discover matching game installation save directories.
    /// </summary>
    public static IReadOnlyList<string> FindEpicInstallSaveRoots(
        IReadOnlyList<string> terms,
        Func<bool>? keepReading = null,
        string? explicitManifestDir = null)
    {
        keepReading ??= static () => true;
        var tokens = NormalizeSearchTokens(terms);
        if (tokens.Length == 0 || !keepReading()) return [];

        string manifestDir = !string.IsNullOrWhiteSpace(explicitManifestDir)
            ? explicitManifestDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "Epic", "EpicGamesLauncher", "Data", "Manifests");
        try
        {
            if (!Directory.Exists(manifestDir)) return [];
            string safeDir = SavePaths.Normalize(manifestDir);
            SavePaths.CheckLinks(safeDir);
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var results = new HashSet<string>(comparer);
            int seen = 0;
            foreach (string file in Directory.EnumerateFiles(safeDir, "*.item", SearchOption.TopDirectoryOnly))
            {
                if (!keepReading() || ++seen > MaxManifestFiles || results.Count >= 16) break;
                try
                {
                    string safeFile = SavePaths.Normalize(file);
                    SavePaths.CheckLinks(safeFile);
                    var fi = new FileInfo(safeFile);
                    if (fi.Length is <= 0 or > MaxManifestBytes) continue;
                    using var doc = JsonDocument.Parse(File.ReadAllText(safeFile, Encoding.UTF8));
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) continue;
                    string display = GetJsonString(doc.RootElement, "DisplayName");
                    string appName = GetJsonString(doc.RootElement, "AppName");
                    string installLoc = GetJsonString(doc.RootElement, "InstallLocation");
                    if (string.IsNullOrWhiteSpace(installLoc) || !Path.IsPathFullyQualified(installLoc)) continue;
                    string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(installLoc));
                    if (!MatchesAnyToken(tokens, display, appName, folderName)) continue;
                    AddSaveSubfolders(installLoc, results, keepReading);
                }
                catch { }
            }
            return results.Take(16).ToArray();
        }
        catch { return []; }
    }

    /// <summary>
    /// Reads GOG Galaxy's <c>galaxy-2.0.db</c> via a transient read-only copy (never locks live GOG client)
    /// to discover matching installed game save folders.
    /// </summary>
    public static IReadOnlyList<string> FindGogInstallSaveRoots(
        IReadOnlyList<string> terms,
        Func<bool>? keepReading = null,
        string? explicitDbPath = null)
    {
        keepReading ??= static () => true;
        var tokens = NormalizeSearchTokens(terms);
        if (tokens.Length == 0 || !keepReading()) return [];

        string dbPath = !string.IsNullOrWhiteSpace(explicitDbPath)
            ? explicitDbPath
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                "GOG.com", "Galaxy", "storage", "galaxy-2.0.db");
        string? tempCopy = null;
        try
        {
            if (!File.Exists(dbPath)) return [];
            string safeDb = SavePaths.Normalize(dbPath);
            SavePaths.CheckLinks(safeDb);
            var fi = new FileInfo(safeDb);
            if (fi.Length is <= 0 or > 64 * 1024 * 1024) return [];

            tempCopy = Path.Combine(Path.GetTempPath(), $"cheatl-gog-{Guid.NewGuid():N}.db");
            File.Copy(safeDb, tempCopy, overwrite: true);

            var csb = new SqliteConnectionStringBuilder
            {
                DataSource = tempCopy,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            };
            using var conn = new SqliteConnection(csb.ConnectionString);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT installationPath FROM InstalledBaseProducts WHERE installationPath IS NOT NULL LIMIT 512";
            using var reader = cmd.ExecuteReader();
            var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            var results = new HashSet<string>(comparer);
            while (reader.Read() && keepReading() && results.Count < 16)
            {
                string installPath = reader.IsDBNull(0) ? "" : reader.GetString(0).Trim();
                if (string.IsNullOrWhiteSpace(installPath) || !Path.IsPathFullyQualified(installPath)) continue;
                string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(installPath));
                if (!MatchesAnyToken(tokens, folderName, installPath)) continue;
                AddSaveSubfolders(installPath, results, keepReading);
            }
            return results.Take(16).ToArray();
        }
        catch { return []; }
        finally
        {
            if (tempCopy != null)
            {
                try { if (File.Exists(tempCopy)) File.Delete(tempCopy); } catch { }
            }
        }
    }

    /// <summary>
    /// Strictly read-only parser for Xbox Game Pass <c>SystemAppData\wgs\&lt;user&gt;\containers.index</c>.
    /// Uses the byte-verified sync state table (1=Synced, 2=Modified, 3=Deleted, 5=Created) and never writes to WGS containers.
    /// </summary>
    public static XboxWgsInspection? InspectXboxWgsIndex(string indexPath)
    {
        try
        {
            string safePath = SavePaths.Normalize(indexPath);
            SavePaths.CheckLinks(safePath);
            var fi = new FileInfo(safePath);
            if (!fi.Exists || fi.Length is < 24 or > 4 * 1024 * 1024) return null;
            byte[] data = File.ReadAllBytes(safePath);
            int offset = 0;

            bool TryReadI32(out int v)
            {
                if (offset + 4 > data.Length) { v = 0; return false; }
                v = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
                offset += 4;
                return true;
            }
            bool TryReadUtf16Prefixed(out string s)
            {
                s = "";
                if (!TryReadI32(out int chars) || chars < 0 || chars > 1024) return false;
                int byteLen = chars * 2;
                if (offset + byteLen > data.Length) return false;
                s = Encoding.Unicode.GetString(data, offset, byteLen);
                offset += byteLen;
                return true;
            }

            if (!TryReadI32(out int version) || version is < 1 or > 32) return null;
            if (!TryReadI32(out int containerCount) || containerCount is < 0 or > 256) return null;
            // Skip 4-byte unknown/flags + UTF-16 package/title hint + 8-byte timestamp + 4-byte header sync state + UTF-16 storeId + 8-byte trailing
            if (!TryReadI32(out _)) return null;
            if (!TryReadUtf16Prefixed(out string packageHint)) return null;
            if (offset + 12 > data.Length) return null;
            offset += 12; // FILETIME(8) + headerSync/flags(4)
            if (!TryReadUtf16Prefixed(out _)) return null;
            if (offset + 8 > data.Length) return null;
            offset += 8;

            string? wgsDir = Path.GetDirectoryName(safePath);
            var containers = new List<XboxWgsContainerEntry>(containerCount);
            for (int i = 0; i < containerCount; i++)
            {
                if (!TryReadUtf16Prefixed(out string name1)) break;
                if (!TryReadUtf16Prefixed(out string name2)) break;
                if (!TryReadUtf16Prefixed(out string subName)) break;
                if (offset + 1 + 4 + 16 + 8 + 8 + 8 > data.Length) break;
                byte containerNum = data[offset++];
                int syncOrFlags = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(offset, 4));
                offset += 4;
                var guid = new Guid(data.AsSpan(offset, 16));
                offset += 16;
                offset += 24; // FILETIME(8) + unknown(8) + size(8)
                _ = containerNum;
                _ = subName;

                string containerId = guid.ToString("N").ToUpperInvariant();
                string containerDir = string.IsNullOrEmpty(wgsDir) ? "" : Path.Combine(wgsDir, containerId);
                byte syncCode = (byte)(syncOrFlags & 0xFF);
                string syncLabel = syncCode switch
                {
                    1 => "Synced",
                    2 => "Modified",
                    3 => "Deleted",
                    5 => "Created",
                    _ => $"Code({syncCode})"
                };
                var blobs = new List<string>();
                if (!string.IsNullOrEmpty(containerDir) && Directory.Exists(containerDir))
                {
                    try
                    {
                        foreach (string f in Directory.EnumerateFiles(containerDir, "*", SearchOption.TopDirectoryOnly).Take(32))
                        {
                            string fn = Path.GetFileName(f);
                            if (fn.StartsWith("container.", StringComparison.OrdinalIgnoreCase)) continue;
                            blobs.Add(f);
                        }
                    }
                    catch { }
                }
                string friendly = !string.IsNullOrWhiteSpace(name2) ? name2 : name1;
                containers.Add(new XboxWgsContainerEntry(friendly, containerId, containerDir, syncCode, syncLabel, blobs));
            }
            return new XboxWgsInspection(safePath, version, packageHint, containers);
        }
        catch { return null; }
    }

    /// <summary>
    /// Discovers read-only Xbox Game Pass WGS (<c>%LOCALAPPDATA%\Packages\*\SystemAppData\wgs</c>) and
    /// PGS (<c>%SystemDrive%\XboxGames\GameSave\pgs</c>) directories matching the given game terms.
    /// </summary>
    public static IReadOnlyList<string> FindXboxGamePassSaveRoots(
        IReadOnlyList<string> terms,
        Func<Environment.SpecialFolder, string>? folderPath = null,
        Func<bool>? keepReading = null)
    {
        folderPath ??= Environment.GetFolderPath;
        keepReading ??= static () => true;
        var tokens = NormalizeSearchTokens(terms);
        if (tokens.Length == 0 || !keepReading()) return [];

        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var results = new HashSet<string>(comparer);

        string localApp = folderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localApp))
        {
            string packages = Path.Combine(localApp, "Packages");
            if (Directory.Exists(packages))
            {
                try
                {
                    int checkedPkgs = 0;
                    foreach (string pkgDir in Directory.EnumerateDirectories(packages))
                    {
                        if (!keepReading() || ++checkedPkgs > 512 || results.Count >= 8) break;
                        string pkgName = Path.GetFileName(pkgDir);
                        if (!MatchesAnyToken(tokens, pkgName)) continue;
                        string wgs = Path.Combine(pkgDir, "SystemAppData", "wgs");
                        try
                        {
                            if (Directory.Exists(wgs))
                            {
                                string safeWgs = SavePaths.Normalize(wgs);
                                SavePaths.CheckLinks(safeWgs);
                                results.Add(safeWgs);
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        string? sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
        if (!string.IsNullOrWhiteSpace(sysRoot) && keepReading())
        {
            string pgs = Path.Combine(sysRoot, "XboxGames", "GameSave", "pgs");
            if (Directory.Exists(pgs))
            {
                try
                {
                    foreach (string child in Directory.EnumerateDirectories(pgs).Take(64))
                    {
                        if (!keepReading() || results.Count >= 8) break;
                        string childName = Path.GetFileName(child);
                        if (!MatchesAnyToken(tokens, childName)) continue;
                        string containersRoot = Path.Combine(child, "current", "ContainersRoot");
                        string target = Directory.Exists(containersRoot) ? containersRoot : child;
                        try
                        {
                            string safe = SavePaths.Normalize(target);
                            SavePaths.CheckLinks(safe);
                            results.Add(safe);
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }
        return results.ToArray();
    }

    /// <summary>
    /// Creates a verified whole-directory snapshot backup before editing multi-file or cloud-synced saves.
    /// Skips symlinks/reparse points, enforces 128 MiB / 1,000 files safety bounds, and writes a SHA-256 manifest.
    /// </summary>
    public static WholeDirectorySnapshotReceipt CreateWholeDirectorySnapshot(string saveFileOrDirPath, string backupRootDirectory)
    {
        string normalizedSrc = SavePaths.Normalize(saveFileOrDirPath);
        SavePaths.CheckLinks(normalizedSrc);
        string sourceDir = Directory.Exists(normalizedSrc)
            ? Path.TrimEndingDirectorySeparator(normalizedSrc)
            : Path.TrimEndingDirectorySeparator(Path.GetDirectoryName(normalizedSrc)
                ?? throw new InvalidDataException("无法解析存档所在目录。"));
        if (sourceDir.Equals(Path.GetPathRoot(sourceDir), SavePaths.Comparison))
            throw new InvalidDataException("禁止对磁盘根目录执行整目录快照。");
        SavePaths.CheckLinks(sourceDir);

        string safeBackupRoot = Path.TrimEndingDirectorySeparator(SavePaths.Normalize(backupRootDirectory));
        string folderLeaf = Path.GetFileName(sourceDir);
        string stamp = DateTimeOffset.UtcNow.ToString("yyyyMMdd-HHmmss");
        string snapshotDir = Path.Combine(safeBackupRoot, "folder-snapshots", $"{folderLeaf}-{stamp}-{Guid.NewGuid().ToString("N")[..6]}");
        Directory.CreateDirectory(snapshotDir);

        var fileEntries = new List<object>();
        int count = 0;
        long totalBytes = 0;
        var pending = new Queue<string>();
        pending.Enqueue(sourceDir);

        while (pending.Count > 0)
        {
            string dir = pending.Dequeue();
            foreach (string subDir in Directory.EnumerateDirectories(dir))
            {
                var attrs = File.GetAttributes(subDir);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                pending.Enqueue(subDir);
            }
            foreach (string file in Directory.EnumerateFiles(dir))
            {
                var attrs = File.GetAttributes(file);
                if ((attrs & FileAttributes.ReparsePoint) != 0) continue;
                if (++count > MaxSnapshotFiles)
                    throw new InvalidDataException($"整目录快照超过文件数上限（{MaxSnapshotFiles}），已停止复制。");
                var fi = new FileInfo(file);
                totalBytes += fi.Length;
                if (totalBytes > MaxSnapshotBytes)
                    throw new InvalidDataException($"整目录快照超过体积上限（{MaxSnapshotBytes / (1024 * 1024)} MiB），已停止复制。");

                string rel = Path.GetRelativePath(sourceDir, file);
                string dst = Path.Combine(snapshotDir, "files", rel);
                string? dstParent = Path.GetDirectoryName(dst);
                if (!string.IsNullOrEmpty(dstParent)) Directory.CreateDirectory(dstParent);
                byte[] bytes = File.ReadAllBytes(file);
                File.WriteAllBytes(dst, bytes);
                string sha = Convert.ToHexString(SHA256.HashData(bytes));
                fileEntries.Add(new { relativePath = rel, length = bytes.Length, sha256 = sha });
            }
        }

        var now = DateTimeOffset.UtcNow;
        string manifestPath = Path.Combine(snapshotDir, "snapshot-manifest.json");
        var manifest = new
        {
            schema = "cheatl.save_folder_snapshot/1",
            sourceDirectory = sourceDir,
            createdUtc = now,
            fileCount = count,
            totalBytes,
            files = fileEntries
        };
        File.WriteAllText(manifestPath, JsonSerializer.Serialize(manifest, new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false));
        return new WholeDirectorySnapshotReceipt(sourceDir, snapshotDir, manifestPath, count, totalBytes, now);
    }

    static string[] NormalizeSearchTokens(IReadOnlyList<string> terms) =>
        terms.Where(t => !string.IsNullOrWhiteSpace(t))
            .Select(t => new string(t.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray()))
            .Where(t => t.Length >= 3)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

    static bool MatchesAnyToken(string[] tokens, params string[] fields)
    {
        foreach (string field in fields)
        {
            if (string.IsNullOrWhiteSpace(field)) continue;
            string norm = new(field.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant).ToArray());
            if (norm.Length < 3) continue;
            foreach (string tok in tokens)
            {
                if (norm.Contains(tok, StringComparison.Ordinal) || tok.Contains(norm, StringComparison.Ordinal))
                    return true;
            }
        }
        return false;
    }

    static string GetJsonString(JsonElement obj, string prop) =>
        obj.TryGetProperty(prop, out var el) && el.ValueKind == JsonValueKind.String ? (el.GetString() ?? "").Trim() : "";

    static void AddSaveSubfolders(string installLoc, HashSet<string> results, Func<bool> keepReading)
    {
        foreach (string sub in SaveSubFolders)
        {
            if (!keepReading()) break;
            string candidate = Path.Combine(installLoc, sub);
            try
            {
                if (Directory.Exists(candidate))
                {
                    string safe = SavePaths.Normalize(candidate);
                    SavePaths.CheckLinks(safe);
                    results.Add(safe);
                }
            }
            catch { }
        }
    }
}
