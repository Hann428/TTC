// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using CheatL.GodotProbe.Unity;

namespace CheatL.GodotProbe.Unreal;

public enum UnrealInstallationStatus { Unknown, Confirmed, VersionUnknown, VersionConflict, InvalidExecutable }

public sealed record UnrealInstallationEvidence(string Code, string Path, string Detail);

public sealed record UnrealInstallationSummary(bool IsUnreal, int? MajorVersion, int? MinorVersion,
    int? PatchVersion, bool UsesIoStore, IReadOnlyList<UnrealInstallationEvidence> EvidenceList)
{
    public UnrealInstallationStatus Status { get; init; }
    public int BytesRead { get; init; }
    public bool BudgetReached { get; init; }
}

public static class UnrealInstallationInspector
{
    public const int MaximumScanBytes = 1024 * 1024;
    public const int MaximumPackageEntries = 100;
    const int MaximumEvidence = 40;
    const int MaximumManifestBytes = 64 * 1024;
    const int SignatureWindowBytes = 128 * 1024;
    const int MaximumResourceBytes = 4 * 1024 * 1024;
    const int PakMagic = 0x5A6F12E1;
    static readonly TimeSpan TimeBudget = TimeSpan.FromSeconds(2);
    static readonly Regex Branch = new(
        """(?<![A-Za-z0-9_+])\+\+UE([45])\+Release-([45])\.([0-9]{1,2})(?:\.([0-9]{1,3}))?(?![A-Za-z0-9_.])""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static readonly Regex EngineBanner = new(
        """(?<![A-Za-z0-9_])Unreal Engine ([45])\.([0-9]{1,2})\.([0-9]{1,3})(?![A-Za-z0-9_.])""",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
    static readonly UTF8Encoding Utf8 = new(false, true);

    sealed record VersionHint(int Major, int Minor, int? Patch);
    sealed record ReadableSection(string Name, uint VirtualAddress, long FileOffset, int Size);
    sealed record PortableImage(IReadOnlyList<ReadableSection> Sections, bool BoundedVersionResource);
    sealed record PackageScope(string Directory, bool LinkedProject);

    sealed class Inspection(CancellationToken token)
    {
        readonly Stopwatch elapsed = Stopwatch.StartNew();
        internal List<UnrealInstallationEvidence> Evidence { get; } = [];
        internal HashSet<VersionHint> Versions { get; } = [];
        internal int BytesRead { get; private set; }
        internal bool BudgetReached { get; set; }
        internal bool UsesIoStore { get; set; }
        internal bool HasAttachedPackage { get; set; }
        internal int PackageEntries { get; private set; }

        internal bool Continue()
        {
            token.ThrowIfCancellationRequested();
            if (elapsed.Elapsed < TimeBudget) return true;
            BudgetReached = true;
            return false;
        }

        internal bool EnterPackagePath()
        {
            if (!Continue()) return false;
            if (++PackageEntries <= MaximumPackageEntries) return true;
            BudgetReached = true;
            return false;
        }

        internal byte[]? ReadAt(FileStream file, long offset, int count)
        {
            if (!Continue()) return null;
            if (count > MaximumScanBytes - BytesRead)
            {
                BudgetReached = true;
                return null;
            }
            if (offset < 0 || count < 0 || offset > file.Length - count) return null;
            var bytes = new byte[count];
            file.Position = offset;
            file.ReadExactly(bytes);
            BytesRead += count;
            return bytes;
        }

        internal void Note(string code, string path, string detail)
        {
            if (Evidence.Count >= MaximumEvidence)
            {
                BudgetReached = true;
                return;
            }
            var row = new UnrealInstallationEvidence(code, path, detail);
            if (!Evidence.Contains(row)) Evidence.Add(row);
        }

        internal void Version(string code, string path, VersionHint hint)
        {
            if (Versions.Count >= MaximumEvidence && !Versions.Contains(hint))
            {
                BudgetReached = true;
                return;
            }
            Versions.Add(hint);
            Note(code, path, FormattableString.Invariant($"{hint.Major}.{hint.Minor}{(hint.Patch is int p ? "." + p.ToString(CultureInfo.InvariantCulture) : "")}"));
        }

        internal UnrealInstallationSummary Finish(UnrealInstallationStatus? forced = null)
        {
            var distinctFamilies = Versions.Select(version => (version.Major, version.Minor)).Distinct().ToArray();
            var patches = Versions.Select(version => version.Patch).OfType<int>().Distinct().ToArray();
            bool conflict = distinctFamilies.Length > 1 || patches.Length > 1;
            bool hasVersion = Versions.Count > 0 && !conflict;
            var status = forced ?? (conflict ? UnrealInstallationStatus.VersionConflict
                : hasVersion ? UnrealInstallationStatus.Confirmed : HasAttachedPackage
                ? UnrealInstallationStatus.VersionUnknown : UnrealInstallationStatus.Unknown);
            return new(status is UnrealInstallationStatus.Confirmed or UnrealInstallationStatus.VersionConflict
                    or UnrealInstallationStatus.VersionUnknown,
                hasVersion ? distinctFamilies[0].Major : null, hasVersion ? distinctFamilies[0].Minor : null,
                hasVersion && patches.Length == 1 ? patches[0] : null, UsesIoStore, Evidence.AsReadOnly())
            { Status = status, BytesRead = BytesRead, BudgetReached = BudgetReached };
        }
    }

    public static UnrealInstallationSummary Inspect(string executablePath, CancellationToken cancellationToken = default)
    {
        var inspection = new Inspection(cancellationToken);
        string exe = "";
        try
        {
            if (!inspection.Continue()) return inspection.Finish();
            exe = UnityStaticMetadata.LocalFullPath(executablePath);
            if (!Path.GetExtension(exe).Equals(".exe", StringComparison.OrdinalIgnoreCase)
                || exe.AsSpan(Path.GetPathRoot(exe)!.Length).Contains(':'))
                return Invalid(inspection, exe, "需要本地普通 .exe 文件。");
            try
            {
                if (!UnityStaticMetadata.IsExistingPlainFile(exe))
                    return Invalid(inspection, exe, "需要本地普通 .exe 文件。");
            }
            catch (NotSupportedException)
            {
                return Invalid(inspection, exe, "不跟随包含重解析点的安装路径。");
            }
            using var binary = OpenRead(exe);
            if (ReadPortableImage(binary, inspection) is not { } image)
                return Invalid(inspection, exe, "PE 可执行映像标头、节表或节范围未通过核对。");

            foreach (var section in image.Sections)
            {
                if (section.Name is not (".rdata" or ".data") || section.Size == 0) continue;
                ReadSectionSignatures(binary, section, exe, inspection);
            }
            if (image.BoundedVersionResource && inspection.Continue() && OperatingSystem.IsWindows())
                ReadVersionResource(exe, inspection);

            string stem = ProjectStem(Path.GetFileNameWithoutExtension(exe));
            foreach (var scope in PackageScopes(Path.GetDirectoryName(exe)!, stem))
            {
                if (!inspection.Continue()) break;
                ReadPackageHeaders(scope, stem, inspection);
                ReadManifests(exe, scope, inspection);
            }
            return inspection.Finish();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            return Invalid(inspection, exe, "无法读取指定的本地普通文件。");
        }
    }

    static UnrealInstallationSummary Invalid(Inspection inspection, string path, string detail)
    {
        inspection.Note("INVALID_EXECUTABLE", path, detail);
        return inspection.Finish(UnrealInstallationStatus.InvalidExecutable);
    }

    static FileStream OpenRead(string path) =>
        new(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1, FileOptions.RandomAccess);

    static PortableImage? ReadPortableImage(FileStream binary, Inspection inspection)
    {
        var dos = inspection.ReadAt(binary, 0, 64);
        if (dos == null || !dos.AsSpan().StartsWith("MZ"u8)) return null;
        uint ntOffset = ReadUInt32(dos, 60);
        if (ntOffset is < 64 or > 256 * 1024) return null;
        var nt = inspection.ReadAt(binary, ntOffset, 24);
        if (nt == null || !nt.AsSpan().StartsWith("PE\0\0"u8)) return null;
        int machine = ReadUInt16(nt, 4), count = ReadUInt16(nt, 6), optionalLength = ReadUInt16(nt, 20);
        int characteristics = ReadUInt16(nt, 22);
        if (machine is not (0x014C or 0x8664 or 0xAA64) || count is <= 0 or > 96
            || optionalLength is < 96 or > 512 || (characteristics & 0x2002) != 2)
            return null;
        var optional = inspection.ReadAt(binary, ntOffset + 24, optionalLength);
        if (optional == null) return null;
        int directories = ReadUInt16(optional, 0) switch
        {
            0x10B when machine == 0x014C => 96,
            0x20B when machine is 0x8664 or 0xAA64 => 112,
            _ => 0
        };
        if (directories == 0 || optional.Length < directories) return null;
        long tablePosition = ntOffset + 24L + optionalLength;
        uint imageSize = ReadUInt32(optional, 56), headerSize = ReadUInt32(optional, 60);
        if (headerSize < tablePosition + count * 40L || headerSize > binary.Length) return null;
        var table = inspection.ReadAt(binary, tablePosition, count * 40);
        if (table == null) return null;
        var sections = new List<ReadableSection>();
        var spans = new List<(long Start, long End)>();
        for (int index = 0; index < count; index++)
        {
            var section = table.AsSpan(index * 40, 40);
            uint address = ReadUInt32(section, 12), virtualSize = ReadUInt32(section, 8);
            uint size = ReadUInt32(section, 16), offset = ReadUInt32(section, 20);
            if (size == 0) continue;
            long end = offset + (long)size;
            if (offset < headerSize || end > binary.Length || size > int.MaxValue
                || address < headerSize || address >= imageSize || address + (long)virtualSize > imageSize
                || spans.Any(span => offset < span.End && span.Start < end))
                return null;
            spans.Add((offset, end));
            if ((ReadUInt32(section, 36) & 0x40000040u) != 0x40000040u) continue;
            var nameBytes = section[..8];
            int endOfName = nameBytes.IndexOf((byte)0);
            string name = Encoding.ASCII.GetString(endOfName < 0 ? nameBytes : nameBytes[..endOfName]);
            int readableSize = virtualSize == 0 ? (int)size : (int)Math.Min(size, virtualSize);
            sections.Add(new(name, address, offset, readableSize));
        }
        if (spans.Count == 0) return null;

        bool hasResource = false;
        if (optional.Length >= directories + 24 && ReadUInt32(optional, directories - 4) >= 3)
        {
            uint start = ReadUInt32(optional, directories + 16), length = ReadUInt32(optional, directories + 20);
            hasResource = start > 0 && length is > 0 and <= MaximumResourceBytes && sections.Any(section =>
                start >= section.VirtualAddress && start + (long)length <= section.VirtualAddress + (long)section.Size);
        }
        return new(sections, hasResource);
    }

    static void ReadSectionSignatures(FileStream binary, ReadableSection section, string path, Inspection inspection)
    {
        int head = Math.Min(section.Size, SignatureWindowBytes);
        if (inspection.ReadAt(binary, section.FileOffset, head) is { } start)
            CollectBinaryBranches(start, path, inspection, truncatedAtEnd: head < section.Size);
        if (section.Size <= head || !inspection.Continue()) return;

        // Probe bounded intermediate windows across large .rdata/.data sections before falling back to tail.
        const int OverlapBytes = 128;
        int tail = Math.Min(section.Size - head, SignatureWindowBytes / 2);
        long tailStart = section.Size - tail;
        int cursor = Math.Max(0, head - OverlapBytes);
        bool reachedTail = cursor >= tailStart;
        while (cursor < tailStart && inspection.Continue())
        {
            int slice = Math.Min((int)(tailStart - cursor + OverlapBytes), SignatureWindowBytes);
            slice = Math.Min(slice, section.Size - cursor);
            if (slice <= 0 || inspection.ReadAt(binary, section.FileOffset + cursor, slice) is not { } mid)
                break;
            CollectBinaryBranches(mid, path, inspection, truncatedAtEnd: cursor + slice < section.Size);
            int step = Math.Max(1, slice - OverlapBytes);
            if (cursor + slice >= tailStart) { reachedTail = true; break; }
            cursor += step;
        }
        if (!inspection.Continue()) return;
        if (!reachedTail) inspection.BudgetReached = true;
        long overlappedTailStart = Math.Max(0, tailStart - OverlapBytes);
        int overlappedTailLen = (int)Math.Min(section.Size - overlappedTailStart, SignatureWindowBytes);
        if (overlappedTailLen > 0 && inspection.ReadAt(binary, section.FileOffset + overlappedTailStart, overlappedTailLen) is { } end)
            CollectBinaryBranches(end, path, inspection, truncatedAtEnd: false);
    }

    static void CollectBinaryBranches(byte[] bytes, string path, Inspection inspection, bool truncatedAtEnd)
    {
        CollectBranches(Encoding.ASCII.GetString(bytes), code: "PE_RELEASE_BRANCH", path, inspection, truncatedAtEnd);
        for (int parity = 0; parity < 2 && bytes.Length > parity; parity++)
        {
            int usable = (bytes.Length - parity) & ~1;
            CollectBranches(Encoding.Unicode.GetString(bytes, parity, usable), "PE_RELEASE_BRANCH",
                path, inspection, truncatedAtEnd);
        }
    }

    static void CollectBranches(string value, string code, string path, Inspection inspection, bool truncatedAtEnd = false,
        bool includeBanner = true)
    {
        try
        {
            foreach (Match match in Branch.Matches(value))
            {
                if (!inspection.Continue()) break;
                if (truncatedAtEnd && match.Index + match.Length == value.Length) continue;
                int branchMajor = match.Groups[1].ValueSpan[0] - '0';
                int versionMajor = match.Groups[2].ValueSpan[0] - '0';
                int minor = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
                int? patch = match.Groups[4].Success ? int.Parse(match.Groups[4].ValueSpan, CultureInfo.InvariantCulture) : null;
                if (branchMajor == versionMajor && IsSupportedVersion(versionMajor, minor, patch))
                    inspection.Version(code, path, new(branchMajor, minor, patch));
            }
            if (includeBanner)
            {
                string bannerCode = code == "PE_RELEASE_BRANCH" ? "PE_ENGINE_BANNER" : code;
                foreach (Match match in EngineBanner.Matches(value))
                {
                    if (!inspection.Continue()) break;
                    if (truncatedAtEnd && match.Index + match.Length == value.Length) continue;
                    int major = match.Groups[1].ValueSpan[0] - '0';
                    int minor = int.Parse(match.Groups[2].ValueSpan, CultureInfo.InvariantCulture);
                    int patch = int.Parse(match.Groups[3].ValueSpan, CultureInfo.InvariantCulture);
                    if (IsSupportedVersion(major, minor, patch))
                        inspection.Version(bannerCode, path, new(major, minor, patch));
                }
            }
        }
        catch (RegexMatchTimeoutException) { inspection.BudgetReached = true; }
    }

    static bool IsSupportedVersion(int major, int minor, int? patch) =>
        (major == 4 && minor is >= 0 and <= 27 || major == 5 && minor is >= 0 and <= 5)
        && patch is null or >= 0 and <= 999;

    static void ReadVersionResource(string executable, Inspection inspection)
    {
        var info = FileVersionInfo.GetVersionInfo(executable);
        string[] relevant =
        [
            info.ProductName ?? "", info.FileDescription ?? "", info.Comments ?? "",
            info.ProductVersion ?? "", info.FileVersion ?? ""
        ];
        foreach (string field in relevant.Where(value => value.Length is > 0 and <= 4096))
            CollectBranches(field, "PE_VERSION_BRANCH", executable, inspection);
        if (relevant.Take(3).Any(value => value.Equals("Unreal Engine", StringComparison.OrdinalIgnoreCase))
            && IsSupportedVersion(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart))
            inspection.Version("PE_VERSION_RESOURCE", executable, new(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart));
    }

    static IEnumerable<PackageScope> PackageScopes(string directory, string stem)
    {
        var location = new DirectoryInfo(directory);
        yield return new(directory, SameName(location.Name, stem));
        if (stem.Length > 0)
        {
            string nestedProject = Path.Combine(directory, stem);
            if (Directory.Exists(nestedProject))
                yield return new(nestedProject, LinkedProject: true);
        }
        if (location.Parent is { Parent: not null } parent)
        {
            yield return new(parent.FullName, SameName(parent.Name, stem));
            if ((SameName(location.Name, "Win64") || SameName(location.Name, "Win32") || SameName(location.Name, "WinGDK"))
                && SameName(parent.Name, "Binaries")
                && parent.Parent is { Parent: not null } project)
                yield return new(project.FullName, SameName(project.Name, stem));
        }
    }

    static string ProjectStem(string file)
    {
        int end = file.Length;
        foreach (string marker in new[] { "-Win64-", "-Win32-", "-WinGDK-" })
        {
            int markerIndex = file.LastIndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (markerIndex > 0) end = Math.Min(end, markerIndex);
        }
        return file[..end];
    }

    static bool SameName(string first, string second) => first.Equals(second, StringComparison.OrdinalIgnoreCase);

    static void ReadPackageHeaders(PackageScope scope, string stem, Inspection inspection)
    {
        string directory = Path.Combine(scope.Directory, "Content", "Paks");
        try
        {
            _ = UnityStaticMetadata.IsExistingPlainFile(directory);
            if (!Directory.Exists(directory)) return;
            foreach (string path in Directory.EnumerateFiles(directory))
            {
                if (!inspection.EnterPackagePath()) break;
                try
                {
                    string name = Path.GetFileNameWithoutExtension(path);
                    bool associated = scope.LinkedProject || SameName(name, stem)
                        || name.StartsWith(stem + "-", StringComparison.OrdinalIgnoreCase) || inspection.Versions.Count > 0;
                    if (!associated || !UnityStaticMetadata.IsExistingPlainFile(path)) continue;
                    var extension = Path.GetExtension(path);
                    if (SameName(extension, ".pak") && HasPakFooter(path, inspection))
                    {
                        inspection.HasAttachedPackage = true;
                        inspection.Note("VERIFIED_PAK_FOOTER", path, "包尾标识、版本和索引文件范围匹配。");
                    }
                    else if (SameName(extension, ".utoc") && HasIoStorePair(path, inspection, out byte tocVersion))
                    {
                        inspection.HasAttachedPackage = inspection.UsesIoStore = true;
                        inspection.Note("VERIFIED_IOSTORE_PAIR", path, $"TOC v{tocVersion} 标头有效，存在对应的非空 UCAS。");
                    }
                }
                catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException) { }
            }
        }
        catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException) { }
    }

    static bool HasPakFooter(string path, Inspection inspection)
    {
        using var file = OpenRead(path);
        int length = (int)Math.Min(512, file.Length);
        long footerOffset = file.Length - length;
        if (inspection.ReadAt(file, footerOffset, length) is not { } bytes) return false;
        for (int index = bytes.Length - 44; index >= 0; index--)
        {
            if (ReadUInt32(bytes, index) != PakMagic || ReadUInt32(bytes, index + 4) is 0 or > 12) continue;
            long start = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(index + 8));
            long size = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(index + 16));
            if (start >= 0 && size > 0 && start <= footerOffset + index - size) return true;
        }
        return false;
    }

    static bool HasIoStorePair(string path, Inspection inspection, out byte tocVersion)
    {
        tocVersion = 0;
        using var toc = OpenRead(path);
        if (inspection.ReadAt(toc, 0, 32) is not { } bytes || !bytes.AsSpan().StartsWith("-==--==--==--==-"u8)
            || bytes[16] is 0 or > 12 || ReadUInt32(bytes, 20) is < 32 or > 4096
            || ReadUInt32(bytes, 20) > toc.Length || ReadUInt32(bytes, 24) > 100_000_000)
            return false;
        string data = Path.ChangeExtension(path, ".ucas");
        if (!UnityStaticMetadata.IsExistingPlainFile(data) || new FileInfo(data).Length <= 0)
            return false;
        tocVersion = bytes[16];
        return true;
    }

    static void ReadManifests(string executable, PackageScope scope, Inspection inspection)
    {
        string[] candidates =
        [
            Path.Combine(scope.Directory, "Build.version"),
            Path.Combine(scope.Directory, "Engine", "Build", "Build.version"),
            Path.Combine(scope.Directory, Path.GetFileNameWithoutExtension(executable) + ".target"),
            Path.Combine(scope.Directory, "Manifest_NonUFSFiles_Win64.txt"),
            Path.Combine(scope.Directory, "Manifest_UFSFiles_Win64.txt")
        ];
        foreach (string path in candidates)
        {
            if (!inspection.Continue()) break;
            try
            {
                if (!UnityStaticMetadata.IsExistingPlainFile(path)) continue;
                using var file = OpenRead(path);
                int length = (int)Math.Min(file.Length, MaximumManifestBytes);
                if (inspection.ReadAt(file, 0, length) is not { } bytes) continue;
                string text = DecodeText(bytes);
                CollectBranches(text, "MANIFEST_RELEASE_BRANCH", path, inspection, truncatedAtEnd: length < file.Length);
            }
            catch (Exception error) when (error is IOException or NotSupportedException or UnauthorizedAccessException
                or DecoderFallbackException) { }
        }
    }

    static string DecodeText(ReadOnlySpan<byte> bytes) => bytes switch
    {
        [0xEF, 0xBB, 0xBF, ..] => Utf8.GetString(bytes[3..]),
        [0xFF, 0xFE, ..] => new UnicodeEncoding(false, false, true).GetString(bytes[2..]),
        [0xFE, 0xFF, ..] => new UnicodeEncoding(true, false, true).GetString(bytes[2..]),
        _ => Utf8.GetString(bytes)
    };

    static ushort ReadUInt16(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt16LittleEndian(bytes[offset..]);
    static uint ReadUInt32(ReadOnlySpan<byte> bytes, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(bytes[offset..]);
}
