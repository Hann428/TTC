// SPDX-License-Identifier: GPL-3.0-or-later
// Layout sources and limits: docs/Godot4只读适配.md. No game-specific names.
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using CheatL.Core;
namespace CheatL.GodotProbe;

public sealed record PackEntry(string Path, ulong Offset, ulong Size, bool Encrypted);
public sealed record PackIndex(uint Format, uint Major, uint Minor, uint Patch, IReadOnlyList<PackEntry> Entries);
public static class GodotPackIndex
{
    public static PackIndex Read(Stream stream, PackReadBudget budget, GodotPackLocation? embedded = null)
    {
        if (!stream.CanRead || !stream.CanSeek) throw new InvalidDataException("PCK 必须可定位读取");
        var location = embedded ?? new(0, stream.Length);
        if (location.Start < 0 || location.End < location.Start || location.End > stream.Length)
            throw new InvalidDataException("PCK 包边界无效");
        var utf8 = new UTF8Encoding(false, true);
        using var reader = new BinaryReader(stream, utf8, true);
        int metadataBytes = 0;
        byte[] Read(int n)
        {
            if (stream.Position < location.Start || stream.Position > location.End - n)
                throw new InvalidDataException("PCK 目录截断");
            if (metadataBytes > 4 * 1048576 - n) throw new InvalidDataException("PCK 目录超过 4 MiB 预算");
            metadataBytes += n;
            budget.Charge(n);
            var bytes = reader.ReadBytes(n);
            return bytes.Length == n ? bytes : throw new InvalidDataException("PCK 目录截断");
        }
        uint U() => BitConverter.ToUInt32(Read(4));
        ulong Q() => BitConverter.ToUInt64(Read(8));
        ulong FromPackStart(ulong offset)
        {
            if (offset > (ulong)(location.End - location.Start)) throw new InvalidDataException("PCK 偏移超出包边界");
            return (ulong)location.Start + offset;
        }
        stream.Position = location.Start;
        if (U() != GodotPackLocation.Magic) throw new InvalidDataException("PCK 标识无效");
        uint format = U(), major = U(), minor = U(), patch = U();
        if (format > 4 || format == 0 && major is not (1 or 2) || format == 1 && embedded.HasValue)
            throw new InvalidDataException("PCK 格式尚不支持");
        bool separateDirectory = format >= 3;
        bool allowRelativePaths = separateDirectory || format == 2 && major == 4 && minor >= 4;
        ulong fileBase = 0;
        ulong directory = 0;
        if (format >= 2)
        {
            const uint relativeFileBase = 2;
            uint flags = U();
            fileBase = Q();
            if ((flags & ~relativeFileBase) != 0) throw new InvalidDataException("PCK 加密目录、稀疏包或未知标志尚不支持");
            if (separateDirectory || (flags & relativeFileBase) != 0) fileBase = FromPackStart(fileBase);
            if (separateDirectory) directory = FromPackStart(Q());
        }
        Read(64);
        if (separateDirectory)
        {
            ulong headerEnd = (ulong)stream.Position;
            if (fileBase < headerEnd || directory < headerEnd) throw new InvalidDataException("PCK 数据或目录与包头重叠");
            stream.Position = (long)directory;
        }
        ulong directoryStart = (ulong)stream.Position;
        uint count = U();
        if (count > 50000) throw new InvalidDataException("PCK 目录超过 50000 项预算");
        const string resourcePrefix = "res://";
        // Existing v2 readers use the marker to skip opaque file data.
        uint allowedEntryFlags = format == 2 ? 1u : 0u;
        var entries = new List<PackEntry>(); var paths = new HashSet<string>(StringComparer.Ordinal);
        for (uint i = 0; i < count; i++)
        {
            uint n = U(); if (n is 0 or > 1024) throw new InvalidDataException("PCK 路径长度无效");
            string path = utf8.GetString(Read((int)n)).TrimEnd('\0');
            if (allowRelativePaths)
            {
                if (!path.StartsWith(resourcePrefix, StringComparison.Ordinal)) path = resourcePrefix + path;
                string resource = path[resourcePrefix.Length..];
                if (resource.Contains('\\') || resource.Contains(':') || resource.Split('/').Any(part => part is "" or "." or ".."))
                    throw new InvalidDataException("PCK 路径无效或重复");
            }
            if (!path.StartsWith(resourcePrefix, StringComparison.Ordinal) || path.Any(char.IsControl) || !paths.Add(path))
                throw new InvalidDataException("PCK 路径无效或重复");
            ulong relative = Q(), size = Q(); Read(16); uint flags = format >= 2 ? U() : 0;
            if ((flags & ~allowedEntryFlags) != 0 || relative > ulong.MaxValue - fileBase)
                throw new InvalidDataException("PCK 条目标志或偏移无效");
            ulong offset = relative + fileBase;
            if (offset > (ulong)location.End || size > (ulong)location.End - offset) throw new InvalidDataException("PCK 内容超出包边界");
            entries.Add(new(path, offset, size, (flags & 1) != 0));
        }
        ulong directoryEnd = (ulong)stream.Position;
        if (entries.Any(e => e.Offset < directoryEnd && (!separateDirectory || e.Size > 0 && e.Offset + e.Size > directoryStart)))
            throw new InvalidDataException("PCK 内容与目录重叠");
        return new(format, major, minor, patch, entries);
    }
}

public enum Godot4RuntimeVariant { Unknown, GdScript, DotNet }

public sealed record Godot4VariantInfo(Godot4RuntimeVariant Variant, string DisplayLabel,
    IReadOnlyList<string> Evidence);

public sealed record Godot4Profile(string Version, PackIndex Pack, string ExecutableSha256 = "")
{
    static readonly string[] DotNetModuleNames = ["GodotSharp.dll", "coreclr.dll", "hostfxr.dll", "hostpolicy.dll"];
    static readonly Regex MonoCustomVersion = new(
        @"(?<![A-Za-z0-9_.])(4\.[0-9]+\.[0-9]+(?:\.[A-Za-z0-9_-]+)*\.mono(?:\.[A-Za-z0-9_-]+)*)(?![A-Za-z0-9_.-])",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public bool Embedded { get; private init; }
    public Godot4RuntimeVariant RuntimeVariant { get; init; } = Godot4RuntimeVariant.GdScript;
    public Godot4VariantInfo? VariantInfo { get; init; }
    public bool IsDotNet => RuntimeVariant == Godot4RuntimeVariant.DotNet;
    string? PackagePath { get; init; }
    internal IReadOnlySet<string> AutoloadScripts { get; init; } = new HashSet<string>(StringComparer.Ordinal);
    internal IReadOnlySet<string> AutoloadSceneRoots { get; init; } = new HashSet<string>(StringComparer.Ordinal);

    internal Stream OpenPackage(string executable) => File.OpenRead(PackagePath
        ?? GodotPackLocation.FindSidecar(executable) ?? throw new InvalidDataException("未发现同名 PCK"));

    public static Godot4VariantInfo DetectVariant(string executablePath, IEnumerable<string>? loadedModules = null,
        PackIndex? pack = null)
    {
        var evidence = new List<string>();
        bool hasGodotSharp = false;
        bool hasCoreClrHost = false;
        bool hasRuntimeConfig = false;
        bool hasMonoPack = false;

        void Note(string item)
        {
            if (!evidence.Contains(item, StringComparer.OrdinalIgnoreCase))
                evidence.Add(item);
        }

        if (loadedModules != null)
        {
            foreach (string module in loadedModules)
            {
                string fileName = Path.GetFileName(module);
                if (fileName.Equals("GodotSharp.dll", StringComparison.OrdinalIgnoreCase))
                {
                    hasGodotSharp = true;
                    Note("module:" + fileName);
                }
                else if (DotNetModuleNames.Any(m => fileName.Equals(m, StringComparison.OrdinalIgnoreCase)))
                {
                    hasCoreClrHost = true;
                    Note("module:" + fileName);
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            try
            {
                string? dir = Path.GetDirectoryName(Path.GetFullPath(executablePath));
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                {
                    ScanDotNetDirectory(dir, prefix: "");
                    foreach (string sub in Directory.EnumerateDirectories(dir, "data_*", SearchOption.TopDirectoryOnly))
                    {
                        if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                        ScanDotNetDirectory(sub, prefix: Path.GetFileName(sub) + "/");
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { }
        }

        if (pack != null)
        {
            foreach (var entry in pack.Entries)
            {
                if (entry.Path.StartsWith("res://.godot/mono/", StringComparison.OrdinalIgnoreCase))
                {
                    hasMonoPack = true;
                    Note("pck:.godot/mono/");
                    break;
                }
            }
            if (!hasMonoPack && pack.Entries.Any(e => e.Path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)))
            {
                hasMonoPack = true;
                Note("pck:*.cs");
            }
        }

        bool isDotNet = hasGodotSharp || hasMonoPack || (hasCoreClrHost && (hasRuntimeConfig || loadedModules != null));
        if (isDotNet)
            return new(Godot4RuntimeVariant.DotNet, "Godot 4 (.NET / C#)", evidence.AsReadOnly());

        if (pack?.Entries.Any(e => e.Path.EndsWith(".gd", StringComparison.OrdinalIgnoreCase)
            || e.Path.EndsWith(".gdc", StringComparison.OrdinalIgnoreCase)) == true)
            return new(Godot4RuntimeVariant.GdScript, "Godot 4 (GDScript)", ["pck:gdscript"]);

        if (pack?.Major == 4)
            return new(Godot4RuntimeVariant.GdScript, "Godot 4 (GDScript)", []);

        return new(Godot4RuntimeVariant.Unknown, "Godot 4", []);

        void ScanDotNetDirectory(string directory, string prefix)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(directory, "*", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    if (name.Equals("GodotSharp.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        hasGodotSharp = true;
                        Note(prefix + name);
                    }
                    else if (name.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("hostfxr.dll", StringComparison.OrdinalIgnoreCase))
                    {
                        hasCoreClrHost = true;
                        Note(prefix + name);
                    }
                    else if (name.EndsWith(".runtimeconfig.json", StringComparison.OrdinalIgnoreCase))
                    {
                        hasRuntimeConfig = true;
                        Note(prefix + name);
                    }
                }
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { }
        }
    }

    static bool IsSupportedFormatForVersion(uint format, uint minor, bool isDotNet) =>
        minor switch
        {
            3 or 4 => format is 1 or 2 || (isDotNet && format == 3),
            5 => format is 2 or 3,
            0 or 1 or 2 when isDotNet => format is 2 or 3,
            _ => false
        };

    public static Godot4Profile Load(string executable)
    {
        executable = Path.GetFullPath(executable);
        using var exe = File.OpenRead(executable);
        var (packPath, embedded, header) = GodotPackLocation.LocatePackage(executable, exe)
            ?? throw new InvalidDataException("未发现版本头有效的同名或 EXE 内嵌 PCK，无法核对 Godot 版本");
        var preVariant = DetectVariant(executable);
        bool preDotNet = preVariant.Variant == Godot4RuntimeVariant.DotNet;
        bool versionAllowed = header.Major == 4 && (header.Minor is 3 or 4 or 5 || (preDotNet && header.Minor <= 5));
        if (!versionAllowed)
            throw new InvalidDataException($"资源包记录 Godot {header.Version}；此运行时布局尚无具名读取入口");
        if (!IsSupportedFormatForVersion(header.Format, header.Minor, preDotNet))
            throw new InvalidDataException($"Godot 4.{header.Minor} 运行时尚不支持此 PCK 格式");
        using var sidecar = embedded.HasValue ? null : File.OpenRead(packPath);
        var pack = sidecar ?? exe;
        var index = GodotPackIndex.Read(pack, new(), embedded);
        var variant = DetectVariant(executable, pack: index);
        bool isDotNet = variant.Variant == Godot4RuntimeVariant.DotNet;
        if (!IsSupportedFormatForVersion(index.Format, index.Minor, isDotNet))
            throw new InvalidDataException($"Godot 4.{index.Minor} 运行时尚不支持此 PCK 格式");
        if (index.Major != 4 || !(index.Minor is 3 or 4 or 5 || (isDotNet && index.Minor <= 5)))
            throw new InvalidDataException($"发现 Godot {index.Major}.{index.Minor}.{index.Patch}；当前通用结构读取仅接入 4.3-4.5 x64，尚未验证此布局");
        var (autoloadScripts, autoloadSceneRoots) = Godot4ProjectSettings.Autoloads(pack, index);
        const long maxExecutableBytes = 128L * 1048576;
        long engineLength = embedded?.Start ?? exe.Length;
        if (engineLength > maxExecutableBytes)
        {
            if (isDotNet)
            {
                return new($"{index.Major}.{index.Minor}.{index.Patch}", index, "")
                {
                    Embedded = embedded.HasValue,
                    PackagePath = packPath,
                    RuntimeVariant = Godot4RuntimeVariant.DotNet,
                    VariantInfo = variant,
                    AutoloadScripts = autoloadScripts,
                    AutoloadSceneRoots = autoloadSceneRoots
                };
            }
            throw new InvalidDataException("引擎版本检查超过 128 MiB 文件预算");
        }
        using var hash = exe.Length <= maxExecutableBytes ? IncrementalHash.CreateHash(HashAlgorithmName.SHA256) : null;
        var found = new HashSet<string>();
        var monoFound = new HashSet<string>();
        byte[] b = new byte[65536]; string tail = "";
        string? trailingVersion = null;
        exe.Position = 0;
        while (exe.Position < engineLength)
        {
            int length = (int)Math.Min(b.Length, engineLength - exe.Position);
            exe.ReadExactly(b.AsSpan(0, length));
            hash?.AppendData(b, 0, length);
            string text = tail + Encoding.Latin1.GetString(b, 0, length);
            trailingVersion = null;
            foreach (Match m in Regex.Matches(text, @"Godot Engine v(4\.[0-9]+\.[A-Za-z0-9_.-]+)", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1)))
            {
                if (m.Index + m.Length == text.Length) trailingVersion = m.Groups[1].Value;
                else found.Add(m.Groups[1].Value);
            }
            if (isDotNet && found.Count == 0 && monoFound.Count < 4)
            {
                foreach (Match m in MonoCustomVersion.Matches(text))
                    if (m.Index + m.Length < text.Length || exe.Position == engineLength)
                        monoFound.Add(m.Groups[1].Value);
            }
            tail = text[^Math.Min(256, text.Length)..];
        }
        if (trailingVersion != null) found.Add(trailingVersion);
        string expectedPrefix = $"4.{index.Minor}.";
        string resolvedVersion;
        if (found.Count == 1 && found.Single().StartsWith(expectedPrefix, StringComparison.Ordinal))
        {
            resolvedVersion = found.Single();
        }
        else if (isDotNet)
        {
            resolvedVersion = monoFound.FirstOrDefault(v => v.StartsWith(expectedPrefix, StringComparison.Ordinal))
                ?? $"{index.Major}.{index.Minor}.{index.Patch}";
        }
        else
        {
            throw new InvalidDataException($"EXE 与 PCK 的 Godot 4.{index.Minor} 版本证据不足或冲突");
        }
        if (hash != null)
        {
            int length;
            while ((length = exe.Read(b)) > 0) hash.AppendData(b, 0, length);
        }
        string digest = hash == null ? "" : Convert.ToHexString(hash.GetHashAndReset());
        return new(resolvedVersion, index, digest)
        {
            Embedded = embedded.HasValue,
            PackagePath = packPath,
            RuntimeVariant = variant.Variant,
            VariantInfo = variant,
            AutoloadScripts = autoloadScripts,
            AutoloadSceneRoots = autoloadSceneRoots
        };
    }
}
