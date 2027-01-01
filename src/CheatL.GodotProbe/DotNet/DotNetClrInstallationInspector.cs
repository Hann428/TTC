// SPDX-License-Identifier: GPL-3.0-or-later
using System.Diagnostics;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using CheatL.Core;

namespace CheatL.GodotProbe.DotNet;

internal enum DotNetRuntimeKind
{
    Unknown,
    CoreClr,
    Framework
}

internal sealed record DotNetClrInstallInfo(
    bool IsDotNet,
    DotNetRuntimeKind RuntimeKind,
    bool IsGodot4DotNet,
    bool IsMonoGameOrFna,
    string Architecture,
    string RuntimeVersion,
    string? RuntimeModulePath,
    string? LocalDacPath,
    string? GameAssemblyHint,
    int? GodotMajor = null,
    int? GodotMinor = null,
    int? GodotPatch = null);

/// <summary>
/// Read-only static + module-list inspector for x64/x86 .NET (CoreCLR &amp; .NET Framework) games,
/// including Godot 4 (.NET / C#) exports and MonoGame / FNA / standalone .NET titles.
/// Explicitly excludes Unity Mono / IL2CPP so it never competes with Unity adapters.
/// </summary>
internal static class DotNetClrInstallationInspector
{
    static readonly string[] UnityExclusionModules =
    [
        "UnityPlayer.dll",
        "GameAssembly.dll",
        "mono.dll",
        "mono-2.0.dll",
        "mono-2.0-bdwgc.dll",
        "mono-2.0-boehm.dll",
        "mono-2.0-sgen.dll"
    ];

    static readonly string[] FrameworkDllPrefixes =
    [
        "system.", "microsoft.", "mscorlib", "netstandard", "godotsharp", "godotplugins",
        "monogame.", "fna", "sdl", "vortice.", "sharpdx", "opentk", "silk.net", "newtonsoft.",
        "0harmony", "harmony", "sentry", "steamworks", "facepunch.", "fmod", "spine",
        "nlog", "serilog", "sqlite", "litedb", "yamldotnet", "skiasharp", "imgui", "stb",
        "mono.", "coreclr", "clr", "hostfxr", "hostpolicy", "mscordac", "mscordbi", "clrgc",
        "clrjit", "api-ms-", "ucrtbase", "vcruntime", "msvcp", "libgodot", "libspine", "libfmod"
    ];

    internal static bool HasUnityMarkers(string executablePath, IReadOnlyList<ModuleInfo>? modules)
    {
        if (modules != null && modules.Any(m =>
                UnityExclusionModules.Any(u => m.Name.Equals(u, StringComparison.OrdinalIgnoreCase))))
            return true;

        if (!string.IsNullOrWhiteSpace(executablePath))
        {
            string? dir = Path.GetDirectoryName(executablePath);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
            {
                if (File.Exists(Path.Combine(dir, "UnityPlayer.dll"))
                    || File.Exists(Path.Combine(dir, "GameAssembly.dll")))
                    return true;
            }
        }
        return false;
    }

    internal static bool MatchesLiveModules(IMemorySource source)
    {
        if (HasUnityMarkers(source.ExecutablePath, source.Modules))
            return false;
        return source.Modules.Any(static m =>
            m.Name.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase)
            || m.Name.Equals("clr.dll", StringComparison.OrdinalIgnoreCase));
    }

    internal static DotNetClrInstallInfo Inspect(string executablePath, IReadOnlyList<ModuleInfo>? modules = null)
    {
        if (string.IsNullOrWhiteSpace(executablePath) || HasUnityMarkers(executablePath, modules))
            return new(false, DotNetRuntimeKind.Unknown, false, false, "Unknown", "", null, null, null);

        string arch = DetectPeArchitecture(executablePath);
        string? dir = Path.GetDirectoryName(executablePath);

        ModuleInfo? coreClrMod = modules?.FirstOrDefault(static m =>
            m.Name.Equals("coreclr.dll", StringComparison.OrdinalIgnoreCase));
        ModuleInfo? desktopClrMod = modules?.FirstOrDefault(static m =>
            m.Name.Equals("clr.dll", StringComparison.OrdinalIgnoreCase));

        bool hasGodotSharpMod = modules?.Any(static m =>
            m.Name.Equals("GodotSharp.dll", StringComparison.OrdinalIgnoreCase)) == true;
        bool hasMonoGameMod = modules?.Any(static m =>
            m.Name.StartsWith("MonoGame.Framework", StringComparison.OrdinalIgnoreCase)
            || m.Name.Equals("FNA.dll", StringComparison.OrdinalIgnoreCase)) == true;

        var searchDirs = CollectDotNetSearchDirectories(dir, coreClrMod?.Path, desktopClrMod?.Path);
        string? coreClrPath = !string.IsNullOrWhiteSpace(coreClrMod?.Path) && File.Exists(coreClrMod.Path)
            ? coreClrMod.Path
            : FindFileInDirs(searchDirs, "coreclr.dll");
        string? desktopClrPath = !string.IsNullOrWhiteSpace(desktopClrMod?.Path) && File.Exists(desktopClrMod.Path)
            ? desktopClrMod.Path
            : FindFileInDirs(searchDirs, "clr.dll");

        bool hasRuntimeConfig = FindFileByPatternInDirs(searchDirs, "*.runtimeconfig.json") != null;
        bool hasHostFxr = FindFileInDirs(searchDirs, "hostfxr.dll") != null;
        bool hasGodotSharpDisk = FindFileInDirs(searchDirs, "GodotSharp.dll") != null;
        bool hasMonoGameDisk = FindFileInDirs(searchDirs, "MonoGame.Framework.dll") != null
            || FindFileInDirs(searchDirs, "FNA.dll") != null;
        bool isManagedPe = HasManagedCorHeader(executablePath);

        var godotVer = GodotPackLocation.ReadVersion(executablePath);
        bool isGodot4 = godotVer is { Major: 4 } || hasGodotSharpMod || hasGodotSharpDisk;

        DotNetRuntimeKind kind = DotNetRuntimeKind.Unknown;
        string? runtimeModulePath = null;
        if (coreClrMod != null || coreClrPath != null || hasRuntimeConfig || hasHostFxr)
        {
            kind = DotNetRuntimeKind.CoreClr;
            runtimeModulePath = coreClrPath ?? coreClrMod?.Path;
        }
        else if (desktopClrMod != null || desktopClrPath != null || (isManagedPe && !isGodot4))
        {
            kind = DotNetRuntimeKind.Framework;
            runtimeModulePath = desktopClrPath ?? desktopClrMod?.Path;
        }

        bool isDotNet = kind != DotNetRuntimeKind.Unknown
            && (coreClrMod != null || desktopClrMod != null || coreClrPath != null
                || hasRuntimeConfig || hasGodotSharpDisk || hasMonoGameDisk || isManagedPe);

        if (!isDotNet)
            return new(false, DotNetRuntimeKind.Unknown, false, false, arch, "", null, null, null);

        string runtimeVersion = ReadRuntimeVersion(searchDirs, runtimeModulePath);
        string? dacPath = FindLocalDacPath(kind, runtimeModulePath, runtimeVersion, searchDirs);
        string? gameAssemblyHint = FindLargestGameAssemblyHint(searchDirs, Path.GetFileNameWithoutExtension(executablePath));

        return new DotNetClrInstallInfo(
            IsDotNet: true,
            RuntimeKind: kind,
            IsGodot4DotNet: isGodot4 && (hasGodotSharpMod || hasGodotSharpDisk || coreClrMod != null || coreClrPath != null || hasRuntimeConfig),
            IsMonoGameOrFna: hasMonoGameMod || hasMonoGameDisk,
            Architecture: arch,
            RuntimeVersion: runtimeVersion,
            RuntimeModulePath: runtimeModulePath,
            LocalDacPath: dacPath,
            GameAssemblyHint: gameAssemblyHint,
            GodotMajor: godotVer is { } gv1 ? (int)gv1.Major : null,
            GodotMinor: godotVer is { } gv2 ? (int)gv2.Minor : null,
            GodotPatch: godotVer is { } gv3 ? (int)gv3.Patch : null);
    }

    internal static string? FindLocalDacPath(
        DotNetRuntimeKind kind,
        string? runtimeModulePath,
        string? runtimeVersion,
        IReadOnlyList<string> searchDirs,
        IReadOnlyList<string>? debuggingLibraryFileNames = null)
    {
        var candidateNames = new List<string>();
        if (debuggingLibraryFileNames != null)
        {
            foreach (string name in debuggingLibraryFileNames)
            {
                if (!string.IsNullOrWhiteSpace(name))
                    candidateNames.Add(Path.GetFileName(name));
            }
        }
        if (kind == DotNetRuntimeKind.CoreClr)
        {
            candidateNames.Add("mscordaccore.dll");
            candidateNames.Add("mscordaccore_amd64_amd64_*.dll");
        }
        else if (kind == DotNetRuntimeKind.Framework)
        {
            candidateNames.Add("mscordacwks.dll");
        }

        var dirs = new List<string>();
        if (!string.IsNullOrWhiteSpace(runtimeModulePath))
        {
            string? rtDir = Path.GetDirectoryName(runtimeModulePath);
            if (!string.IsNullOrEmpty(rtDir) && Directory.Exists(rtDir))
                dirs.Add(rtDir);
        }
        foreach (string d in searchDirs)
        {
            if (!string.IsNullOrEmpty(d) && Directory.Exists(d)
                && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                dirs.Add(d);
        }

        // Offline local shared .NET runtimes (zero network symbol server downloads)
        if (kind == DotNetRuntimeKind.CoreClr && !string.IsNullOrWhiteSpace(runtimeVersion))
        {
            string cleanVer = ExtractSemVerPrefix(runtimeVersion);
            foreach (string sharedRoot in CandidateDotNetSharedRoots())
            {
                if (!string.IsNullOrEmpty(cleanVer))
                {
                    string exact = Path.Combine(sharedRoot, cleanVer);
                    if (Directory.Exists(exact) && !dirs.Contains(exact, StringComparer.OrdinalIgnoreCase))
                        dirs.Add(exact);
                }
            }
        }
        else if (kind == DotNetRuntimeKind.Framework)
        {
            string fw64 = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "Microsoft.NET", "Framework64", "v4.0.30319");
            if (Directory.Exists(fw64) && !dirs.Contains(fw64, StringComparer.OrdinalIgnoreCase))
                dirs.Add(fw64);
        }

        foreach (string d in dirs)
        {
            foreach (string pattern in candidateNames)
            {
                if (pattern.Contains('*', StringComparison.Ordinal))
                {
                    string? found = FindFileByPatternInDir(d, pattern);
                    if (found != null) return found;
                }
                else
                {
                    string full = Path.Combine(d, pattern);
                    if (File.Exists(full)) return full;
                }
            }
        }
        return null;
    }

    internal static string DetectPeArchitecture(string executablePath)
    {
        try
        {
            if (!File.Exists(executablePath)) return "Unknown";
            using var stream = File.OpenRead(executablePath);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var machine = pe.PEHeaders.CoffHeader.Machine;
            return machine switch
            {
                Machine.Amd64 => "x64",
                Machine.I386 => "x86",
                Machine.Arm64 => "ARM64",
                _ => pe.PEHeaders.PEHeader?.Magic switch
                {
                    PEMagic.PE32Plus => "x64",
                    PEMagic.PE32 => "x86",
                    _ => "Unknown"
                }
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return "Unknown";
        }
    }

    static bool HasManagedCorHeader(string executablePath)
    {
        try
        {
            if (!File.Exists(executablePath)) return false;
            using var stream = File.OpenRead(executablePath);
            using var pe = new PEReader(stream, PEStreamOptions.LeaveOpen);
            return pe.PEHeaders.CorHeader != null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or ArgumentException)
        {
            return false;
        }
    }

    static List<string> CollectDotNetSearchDirectories(string? exeDir, string? coreClrModPath, string? desktopClrModPath)
    {
        var dirs = new List<string>();
        void Add(string? d)
        {
            if (!string.IsNullOrWhiteSpace(d) && Directory.Exists(d)
                && !dirs.Contains(d, StringComparer.OrdinalIgnoreCase))
                dirs.Add(d);
        }

        if (!string.IsNullOrWhiteSpace(coreClrModPath)) Add(Path.GetDirectoryName(coreClrModPath));
        if (!string.IsNullOrWhiteSpace(desktopClrModPath)) Add(Path.GetDirectoryName(desktopClrModPath));
        Add(exeDir);

        if (!string.IsNullOrEmpty(exeDir) && Directory.Exists(exeDir))
        {
            try
            {
                foreach (string sub in Directory.EnumerateDirectories(exeDir, "data_*", SearchOption.TopDirectoryOnly))
                    Add(sub);
                string binSub = Path.Combine(exeDir, "bin");
                if (Directory.Exists(binSub)) Add(binSub);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return dirs;
    }

    static IEnumerable<string> CandidateDotNetSharedRoots()
    {
        string? dotnetRoot = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (!string.IsNullOrWhiteSpace(dotnetRoot))
            yield return Path.Combine(dotnetRoot, "shared", "Microsoft.NETCore.App");

        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(progFiles))
            yield return Path.Combine(progFiles, "dotnet", "shared", "Microsoft.NETCore.App");
    }

    static string ReadRuntimeVersion(IReadOnlyList<string> dirs, string? runtimeModulePath)
    {
        string? rc = FindFileByPatternInDirs(dirs, "*.runtimeconfig.json");
        if (rc != null)
        {
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(rc));
                if (doc.RootElement.TryGetProperty("runtimeOptions", out var opts))
                {
                    if (opts.TryGetProperty("includedFrameworks", out var inc) && inc.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var fw in inc.EnumerateArray())
                        {
                            if (fw.TryGetProperty("name", out var n) && n.GetString() == "Microsoft.NETCore.App"
                                && fw.TryGetProperty("version", out var v) && v.GetString() is { Length: > 0 } vs)
                                return vs;
                        }
                    }
                    if (opts.TryGetProperty("framework", out var single)
                        && single.TryGetProperty("version", out var sv) && sv.GetString() is { Length: > 0 } svs)
                        return svs;
                    if (opts.TryGetProperty("tfm", out var tfm) && tfm.GetString() is { Length: > 0 } tfms)
                        return tfms;
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
            }
        }

        if (!string.IsNullOrWhiteSpace(runtimeModulePath) && File.Exists(runtimeModulePath))
        {
            try
            {
                var fv = FileVersionInfo.GetVersionInfo(runtimeModulePath);
                if (!string.IsNullOrWhiteSpace(fv.FileVersion))
                    return fv.FileVersion;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return "";
    }

    static string? FindLargestGameAssemblyHint(IReadOnlyList<string> dirs, string exeStem)
    {
        string? best = null;
        long bestSize = 0;
        foreach (string d in dirs)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(d, "*.dll", SearchOption.TopDirectoryOnly))
                {
                    string name = Path.GetFileName(file);
                    string lower = name.ToLowerInvariant();
                    if (FrameworkDllPrefixes.Any(p => lower.StartsWith(p, StringComparison.Ordinal)))
                        continue;
                    if (!HasManagedCorHeader(file))
                        continue;
                    long len = new FileInfo(file).Length;
                    if (Path.GetFileNameWithoutExtension(name).Equals(exeStem, StringComparison.OrdinalIgnoreCase))
                        return name;
                    if (len > bestSize)
                    {
                        bestSize = len;
                        best = name;
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
            }
        }
        return best;
    }

    static string ExtractSemVerPrefix(string raw)
    {
        int cut = raw.IndexOfAny(['+', '-', ' ']);
        string core = cut > 0 ? raw[..cut] : raw;
        string[] parts = core.Split('.');
        return parts.Length >= 3 ? $"{parts[0]}.{parts[1]}.{parts[2]}" : core;
    }

    static string? FindFileInDirs(IReadOnlyList<string> dirs, string fileName)
    {
        foreach (string d in dirs)
        {
            string full = Path.Combine(d, fileName);
            if (File.Exists(full)) return full;
        }
        return null;
    }

    static string? FindFileByPatternInDirs(IReadOnlyList<string> dirs, string pattern)
    {
        foreach (string d in dirs)
        {
            string? found = FindFileByPatternInDir(d, pattern);
            if (found != null) return found;
        }
        return null;
    }

    static string? FindFileByPatternInDir(string dir, string pattern)
    {
        try
        {
            return Directory.EnumerateFiles(dir, pattern, SearchOption.TopDirectoryOnly).FirstOrDefault();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
