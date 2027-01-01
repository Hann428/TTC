// SPDX-License-Identifier: GPL-3.0-or-later
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace CheatL.Core;

public sealed record PriorsPackStatus(
    string ActiveDirectory,
    int InstalledCatalogCount,
    IReadOnlyList<string> InstalledCatalogs,
    bool IsCompleteFourDb,
    int FieldRuleCount,
    int TopologyRuleCount,
    int StructCooccurrenceCount,
    int OpcodeMotifCount);

public sealed record PriorsPackInstallResult(
    bool Succeeded,
    string ErrorCode,
    string TargetDirectory,
    IReadOnlyList<string> InstalledFiles,
    int CatalogCount,
    int TotalFieldRules,
    string Detail);

/// <summary>
/// Safe, strictly allowlisted installer for optional read-only TTC cross-game prior packs
/// (<c>.zip</c> or local folder). Keeps the core shipped binary 100% clean-install compliant
/// while letting players add or remove the optional 4-DB prior pack with SHA-256 &amp; SQLite
/// header verification and zero-restart hot reload.
/// </summary>
public static class OptionalPriorsPackInstaller
{
    const long MaxSingleEntryBytes = 160_000_000;
    const long MaxTotalBytes = 320_000_000;
    const int MaxEntryCount = 32;

    static readonly byte[] SqliteMagic = Encoding.ASCII.GetBytes("SQLite format 3\0");
    static readonly string[] Sidecars = ["-wal", "-shm", "-journal"];

    public static readonly IReadOnlySet<string> CoreCatalogFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "l0-prior.sqlite",
        "decision-index.sqlite",
        "ct31k-methodology.sqlite",
        "multi-trainer-methodology.sqlite"
    };

    public static readonly IReadOnlySet<string> AllowedPackFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "l0-prior.sqlite",
        "decision-index.sqlite",
        "ct31k-methodology.sqlite",
        "multi-trainer-methodology.sqlite",
        "priors-pack-manifest.json",
        "l0-v87-export-receipt.json",
        "corpus-engine-reclass-v78-summary.json",
        "priors-v50-verification.json",
        "material-engine-v78.jsonl.gz"
    };

    public static string ResolveWritableTargetDirectory(string? explicitTargetDirectory = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitTargetDirectory))
            return Path.GetFullPath(explicitTargetDirectory);

        string appPriors = Path.Combine(AppContext.BaseDirectory, "priors");
        if (IsDirectoryWritableOrCreatable(appPriors))
            return appPriors;

        string? userDir = RuntimePriorGuide.ResolveUserPriorsDirectory();
        if (!string.IsNullOrWhiteSpace(userDir))
            return Path.GetFullPath(userDir);

        return appPriors;
    }

    public static PriorsPackStatus InspectInstalled(string? explicitDirectory = null)
    {
        string targetDir = ResolveInspectDirectory(explicitDirectory);
        var installed = new List<string>(4);
        if (Directory.Exists(targetDir))
        {
            foreach (string catalog in CoreCatalogFiles.OrderBy(static n => n, StringComparer.OrdinalIgnoreCase))
            {
                string path = Path.Combine(targetDir, catalog);
                if (File.Exists(path))
                    installed.Add(catalog);
            }
        }

        var guide = string.IsNullOrWhiteSpace(explicitDirectory)
            ? RuntimePriorGuide.Default
            : RuntimePriorGuide.Load(explicitDirectory);

        return new(
            targetDir,
            installed.Count,
            installed,
            installed.Count == CoreCatalogFiles.Count && guide.L0Loaded && guide.DecisionIndexLoaded && guide.Ct31kLoaded && guide.MultiTrainerLoaded,
            guide.FieldRuleCount,
            guide.TopologyRuleCount,
            guide.StructCooccurrenceCount,
            guide.OpcodeMotifCount);
    }

    public static PriorsPackInstallResult InstallFromZip(
        string zipPath,
        string? targetDirectory = null,
        bool reloadDefault = true)
    {
        if (string.IsNullOrWhiteSpace(zipPath) || !Path.IsPathFullyQualified(zipPath))
            return Fail("invalid_path", "Pack path must be a local full path.");
        string fullZip = Path.GetFullPath(zipPath);
        if (IsNetworkOrReparsePath(fullZip) || !File.Exists(fullZip))
            return Fail("source_missing", "Optional priors pack file not found or not local.");

        string destDir = ResolveWritableTargetDirectory(targetDirectory);
        if (IsNetworkOrReparsePath(destDir))
            return Fail("invalid_target", "Target priors directory must be a local non-reparse path.");

        string stageDir = Path.Combine(Path.GetTempPath(), "cheatl-priors-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stageDir);
            var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;

            using (var archive = ZipFile.OpenRead(fullZip))
            {
                if (archive.Entries.Count == 0 || archive.Entries.Count > MaxEntryCount)
                    return Fail("entry_count_invalid", $"Pack entry count out of bounds ({archive.Entries.Count}).");

                foreach (var entry in archive.Entries)
                {
                    if (string.IsNullOrEmpty(entry.Name) && (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\')))
                        continue;

                    string? normalizedName = NormalizeAllowedPackFileName(entry.FullName);
                    if (normalizedName is null)
                        return Fail("disallowed_entry", $"Rejected disallowed or unsafe pack entry: {entry.FullName}");

                    if (entry.Length <= 0 || entry.Length > MaxSingleEntryBytes)
                        return Fail("entry_size_invalid", $"Pack entry size out of bounds: {normalizedName}");

                    totalBytes += entry.Length;
                    if (totalBytes > MaxTotalBytes)
                        return Fail("pack_too_large", "Optional priors pack exceeds maximum allowed size.");

                    if (staged.ContainsKey(normalizedName))
                        return Fail("duplicate_entry", $"Duplicate entry in pack: {normalizedName}");

                    string outPath = Path.Combine(stageDir, normalizedName);
                    ExtractBounded(entry, outPath, MaxSingleEntryBytes);
                    staged[normalizedName] = outPath;
                }
            }

            return VerifyStageAndCommit(staged, destDir, reloadDefault);
        }
        catch (InvalidDataException)
        {
            return Fail("invalid_zip", "The selected file is not a valid ZIP archive.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Fail("install_failed", ex.Message);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    public static PriorsPackInstallResult InstallFromDirectory(
        string sourceDirectory,
        string? targetDirectory = null,
        bool reloadDefault = true)
    {
        if (string.IsNullOrWhiteSpace(sourceDirectory) || !Path.IsPathFullyQualified(sourceDirectory))
            return Fail("invalid_path", "Source directory must be a local full path.");
        string fullSrc = Path.GetFullPath(sourceDirectory);
        if (IsNetworkOrReparsePath(fullSrc) || !Directory.Exists(fullSrc))
            return Fail("source_missing", "Source directory not found or not local.");

        string destDir = ResolveWritableTargetDirectory(targetDirectory);
        if (IsNetworkOrReparsePath(destDir))
            return Fail("invalid_target", "Target priors directory must be a local non-reparse path.");

        string stageDir = Path.Combine(Path.GetTempPath(), "cheatl-priors-stage-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(stageDir);
            var staged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            long totalBytes = 0;

            foreach (string filePath in Directory.EnumerateFiles(fullSrc, "*", SearchOption.TopDirectoryOnly))
            {
                var fi = new FileInfo(filePath);
                if ((fi.Attributes & FileAttributes.ReparsePoint) != 0)
                    return Fail("reparse_rejected", $"Rejected symlink/reparse file: {fi.Name}");

                if (!AllowedPackFiles.Contains(fi.Name))
                    continue;

                if (fi.Length <= 0 || fi.Length > MaxSingleEntryBytes)
                    return Fail("entry_size_invalid", $"Prior file size out of bounds: {fi.Name}");

                totalBytes += fi.Length;
                if (totalBytes > MaxTotalBytes)
                    return Fail("pack_too_large", "Optional priors folder exceeds maximum allowed size.");

                string outPath = Path.Combine(stageDir, fi.Name);
                File.Copy(filePath, outPath, overwrite: true);
                staged[fi.Name] = outPath;
            }

            return VerifyStageAndCommit(staged, destDir, reloadDefault);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
        {
            return Fail("install_failed", ex.Message);
        }
        finally
        {
            TryDeleteDirectory(stageDir);
        }
    }

    public static PriorsPackInstallResult RemoveInstalledPriors(
        string? targetDirectory = null,
        bool reloadDefault = true)
    {
        var dirsToClean = new List<string>(2);
        if (!string.IsNullOrWhiteSpace(targetDirectory))
        {
            dirsToClean.Add(Path.GetFullPath(targetDirectory));
        }
        else
        {
            dirsToClean.Add(Path.Combine(AppContext.BaseDirectory, "priors"));
            string? userDir = RuntimePriorGuide.ResolveUserPriorsDirectory();
            if (!string.IsNullOrWhiteSpace(userDir))
                dirsToClean.Add(Path.GetFullPath(userDir));
        }

        var removed = new List<string>();
        try
        {
            foreach (string dir in dirsToClean.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (!Directory.Exists(dir) || IsNetworkOrReparsePath(dir))
                    continue;
                foreach (string allowed in AllowedPackFiles)
                {
                    string path = Path.Combine(dir, allowed);
                    if (File.Exists(path))
                    {
                        File.Delete(path);
                        removed.Add(allowed);
                    }
                    foreach (string suffix in Sidecars)
                    {
                        string sc = path + suffix;
                        if (File.Exists(sc)) File.Delete(sc);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(dir).Any())
                    Directory.Delete(dir);
            }

            if (reloadDefault) RuntimePriorGuide.ReloadDefault();
            return new(true, "", dirsToClean[0], removed, 0, 0, "Clean-install state restored.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Fail("remove_failed", ex.Message);
        }
    }

    static PriorsPackInstallResult VerifyStageAndCommit(
        Dictionary<string, string> staged,
        string destDir,
        bool reloadDefault)
    {
        int catalogCount = staged.Keys.Count(k => CoreCatalogFiles.Contains(k));
        if (catalogCount == 0)
            return Fail("no_catalogs", "Pack does not contain any supported TTC prior SQLite catalogs.");

        // Verify SQLite magic header on every .sqlite file before touching destination
        foreach (var kv in staged)
        {
            if (kv.Key.EndsWith(".sqlite", StringComparison.OrdinalIgnoreCase) && !HasValidSqliteMagic(kv.Value))
                return Fail("corrupt_sqlite", $"Invalid SQLite header in {kv.Key}.");
        }

        // Verify manifest SHA-256 hashes when priors-pack-manifest.json is present
        if (staged.TryGetValue("priors-pack-manifest.json", out string? manifestPath))
        {
            string? manifestError = VerifyManifestHashes(manifestPath, staged);
            if (manifestError is not null)
                return Fail("manifest_mismatch", manifestError);
        }

        // Dry-load staged catalogs via RuntimePriorGuide before committing to destination
        string stageDir = Path.GetDirectoryName(staged.Values.First())!;
        var probeGuide = RuntimePriorGuide.Load(stageDir);
        if (!probeGuide.IsAvailable)
            return Fail("catalog_unreadable", "Staged prior catalogs failed read-only validation.");

        Directory.CreateDirectory(destDir);
        if (IsNetworkOrReparsePath(destDir))
            return Fail("invalid_target", "Destination directory resolved to a reparse/network path.");

        var installedNames = new List<string>(staged.Count);
        foreach (var kv in staged.OrderBy(static p => p.Key, StringComparer.OrdinalIgnoreCase))
        {
            string destFile = Path.Combine(destDir, kv.Key);
            foreach (string suffix in Sidecars)
            {
                string sc = destFile + suffix;
                if (File.Exists(sc)) File.Delete(sc);
            }
            string tempDest = destFile + ".incoming";
            File.Copy(kv.Value, tempDest, overwrite: true);
            File.Move(tempDest, destFile, overwrite: true);
            installedNames.Add(kv.Key);
        }

        var activeGuide = reloadDefault ? RuntimePriorGuide.ReloadDefault() : RuntimePriorGuide.Load(destDir);
        return new(
            true,
            "",
            destDir,
            installedNames,
            catalogCount,
            activeGuide.FieldRuleCount,
            $"Installed {catalogCount} catalog(s) ({activeGuide.FieldRuleCount} field rules).");
    }

    static string? VerifyManifestHashes(string manifestPath, Dictionary<string, string> staged)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
        if (!doc.RootElement.TryGetProperty("files", out var filesElem) || filesElem.ValueKind != JsonValueKind.Array)
            return "Manifest is missing a valid 'files' array.";

        foreach (var item in filesElem.EnumerateArray())
        {
            string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
            string? expectedSha = item.TryGetProperty("sha256", out var s) ? s.GetString() : null;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(expectedSha))
                return "Manifest entry is missing 'name' or 'sha256'.";
            if (!AllowedPackFiles.Contains(name))
                return $"Manifest references disallowed file: {name}";
            if (!staged.TryGetValue(name, out string? stagedPath))
                return $"Manifest file missing from pack: {name}";
            string actualSha = ComputeSha256Hex(stagedPath);
            if (!actualSha.Equals(expectedSha.Trim(), StringComparison.OrdinalIgnoreCase))
                return $"SHA-256 mismatch for {name}.";
        }
        return null;
    }

    static string? NormalizeAllowedPackFileName(string fullName)
    {
        if (string.IsNullOrWhiteSpace(fullName)) return null;
        if (fullName.Contains("..", StringComparison.Ordinal) || fullName.Contains(':', StringComparison.Ordinal))
            return null;
        string normalized = fullName.Replace('\\', '/').TrimStart('/');
        if (normalized.StartsWith("priors/", StringComparison.OrdinalIgnoreCase))
            normalized = normalized["priors/".Length..];
        if (normalized.Contains('/', StringComparison.Ordinal))
            return null;
        return AllowedPackFiles.Contains(normalized) ? normalized : null;
    }

    static void ExtractBounded(ZipArchiveEntry entry, string outputPath, long maxBytes)
    {
        using var src = entry.Open();
        using var dst = File.Create(outputPath);
        byte[] buffer = new byte[81920];
        long written = 0;
        int read;
        while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
        {
            written += read;
            if (written > maxBytes)
                throw new InvalidDataException("Archive entry decompressed beyond size limit.");
            dst.Write(buffer, 0, read);
        }
    }

    static bool HasValidSqliteMagic(string path)
    {
        Span<byte> header = stackalloc byte[16];
        using var fs = File.OpenRead(path);
        return fs.Read(header) == 16 && header.SequenceEqual(SqliteMagic);
    }

    static string ComputeSha256Hex(string path)
    {
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(fs)).ToLowerInvariant();
    }

    static string ResolveInspectDirectory(string? explicitDirectory)
    {
        if (!string.IsNullOrWhiteSpace(explicitDirectory))
            return Path.GetFullPath(explicitDirectory);
        string appPriors = Path.Combine(AppContext.BaseDirectory, "priors");
        if (Directory.Exists(appPriors) && CoreCatalogFiles.Any(c => File.Exists(Path.Combine(appPriors, c))))
            return appPriors;
        string? userDir = RuntimePriorGuide.ResolveUserPriorsDirectory();
        if (!string.IsNullOrWhiteSpace(userDir) && Directory.Exists(userDir) && CoreCatalogFiles.Any(c => File.Exists(Path.Combine(userDir, c))))
            return Path.GetFullPath(userDir);
        return appPriors;
    }

    static bool IsDirectoryWritableOrCreatable(string dir)
    {
        try
        {
            if (IsNetworkOrReparsePath(dir)) return false;
            bool existed = Directory.Exists(dir);
            if (!existed) Directory.CreateDirectory(dir);
            string probe = Path.Combine(dir, ".write-probe-" + Guid.NewGuid().ToString("N"));
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            if (!existed && !Directory.EnumerateFileSystemEntries(dir).Any())
                Directory.Delete(dir);
            return true;
        }
        catch
        {
            return false;
        }
    }

    static bool IsNetworkOrReparsePath(string fullPath)
    {
        try
        {
            if (fullPath.StartsWith(@"\\", StringComparison.Ordinal)) return true;
            string? root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root) || new DriveInfo(root).DriveType == DriveType.Network) return true;
            for (var dir = new DirectoryInfo(File.Exists(fullPath) ? Path.GetDirectoryName(fullPath)! : fullPath);
                 dir != null; dir = dir.Parent)
            {
                if (dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0) return true;
            }
            if (File.Exists(fullPath) && (File.GetAttributes(fullPath) & FileAttributes.ReparsePoint) != 0) return true;
            return false;
        }
        catch
        {
            return true;
        }
    }

    static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }

    static PriorsPackInstallResult Fail(string code, string detail) =>
        new(false, code, "", [], 0, 0, detail);
}
