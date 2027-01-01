// SPDX-License-Identifier: GPL-3.0-or-later
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;
using CheatL.Core.GamePacks;
using CheatL.Core.SaveFiles;
using ICSharpCode.Decompiler;
using ICSharpCode.Decompiler.CSharp;
using ICSharpCode.Decompiler.Metadata;
using ICSharpCode.Decompiler.TypeSystem;

namespace CheatL.Core.ReverseRecon;

/// <summary>
/// Strictly read-only, zero-CLR-loading on-demand managed IL -> C# decompiler backed by ICSharpCode.Decompiler (MIT).
/// Never loads target assemblies into the .NET runtime and confines all assembly reference resolution to the
/// target assembly's own directory inside &lt;GAME_ROOT&gt;.
/// </summary>
public static class ManagedMethodDecompiler
{
    public const long MaxAssemblyFileBytes = 64L * 1024 * 1024;
    public const int DefaultMaxChars = 8192;
    public const int MaxAllowedChars = 16384;
    public const int MaxOverloadsPerCall = 4;
    public const int MaxOutlineMethods = 64;

    static readonly HashSet<string> SystemAssemblyPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Microsoft", "mscorlib", "netstandard", "UnityEngine", "Unity.",
        "Mono.", "Newtonsoft.", "FNA", "MonoGame.", "GodotSharp", "Avalonia",
        "PresentationCore", "PresentationFramework", "WindowsBase", "Accessibility"
    };

    /// <summary>
    /// Fast read-only probe checking whether the game directory contains at least one primary ECMA-335
    /// managed game assembly with real IL metadata (excluding IL2CPP native AOT builds).
    /// </summary>
    public static bool HasDecompilableManagedAssemblies(string executablePath, string gameRoot)
    {
        try
        {
            return DiscoverManagedAssemblyPaths(executablePath, gameRoot, maxCount: 4).Count > 0;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Decompiles a single managed method (or all overloads up to 4, or a bounded type outline when methodName is omitted)
    /// from an ECMA-335 assembly located inside the target game's directory tree.
    /// </summary>
    public static ManagedDecompileResult Decompile(
        string executablePath,
        string typeName,
        string? methodName = null,
        string? assemblyFileName = null,
        int maxChars = DefaultMaxChars,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        maxChars = Math.Clamp(maxChars, 512, MaxAllowedChars);
        string trimmedType = (typeName ?? "").Trim();
        string trimmedMethod = (methodName ?? "").Trim();

        if (string.IsNullOrWhiteSpace(trimmedType))
        {
            return new ManagedDecompileResult(
                false, "", "", null, [], "", 0, false, sw.ElapsedMilliseconds, false,
                "必须提供 type_name（例如 PlayerStats 或 Namespace.PlayerStats）。");
        }

        if (string.IsNullOrWhiteSpace(executablePath) || !Path.IsPathFullyQualified(executablePath) || !File.Exists(executablePath))
        {
            return new ManagedDecompileResult(
                false, "", trimmedType, string.IsNullOrEmpty(trimmedMethod) ? null : trimmedMethod,
                [], "", 0, false, sw.ElapsedMilliseconds, false, "未提供有效的游戏可执行文件路径。");
        }

        string normalizedExe;
        string gameRoot;
        List<string> candidateAssemblies;
        try
        {
            normalizedExe = SavePaths.Normalize(executablePath);
            SavePaths.CheckLinks(normalizedExe);
            gameRoot = GamePackIndexer.ResolveGameRootFromExecutable(normalizedExe)
                ?? Path.GetDirectoryName(normalizedExe)!;

            // Check path traversal explicitly before anything else
            if (!string.IsNullOrWhiteSpace(assemblyFileName))
            {
                if (assemblyFileName.Contains("..", StringComparison.Ordinal) ||
                    Path.IsPathRooted(assemblyFileName) ||
                    assemblyFileName.IndexOfAny([':', '\0']) >= 0)
                {
                    return new ManagedDecompileResult(
                        false, assemblyFileName, trimmedType, string.IsNullOrEmpty(trimmedMethod) ? null : trimmedMethod,
                        [], "", 0, false, sw.ElapsedMilliseconds, false,
                        "拒绝非法程序集路径：不允许使用绝对路径、盘符或 '..' 目录穿越。");
                }
            }

            candidateAssemblies = ResolveCandidateAssemblies(normalizedExe, gameRoot, assemblyFileName);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new ManagedDecompileResult(
                false, assemblyFileName ?? "", trimmedType, string.IsNullOrEmpty(trimmedMethod) ? null : trimmedMethod,
                [], "", 0, false, sw.ElapsedMilliseconds, false,
                $"无法安全访问程序集路径：{ex.GetType().Name}");
        }
        if (candidateAssemblies.Count == 0)
        {
            bool looksIl2Cpp = File.Exists(Path.Combine(gameRoot, "GameAssembly.dll"));
            string note = looksIl2Cpp
                ? "当前游戏为 Unity IL2CPP（原生 AOT 编译，无可执行 IL 字节码可反编译）。请改用 ttc_search_static_symbols(scope='all') 与 ttc_find_string_xrefs 侦察 GameAssembly.dll。"
                : string.IsNullOrWhiteSpace(assemblyFileName)
                    ? "在游戏目录下未发现可反编译的 ECMA-335 托管程序集（*.dll）。"
                    : $"未在 <GAME_ROOT> 下找到托管程序集 '{assemblyFileName}'。";
            return new ManagedDecompileResult(
                false, assemblyFileName ?? "", trimmedType, string.IsNullOrEmpty(trimmedMethod) ? null : trimmedMethod,
                [], "", 0, false, sw.ElapsedMilliseconds, looksIl2Cpp, note);
        }

        string? lastError = null;
        foreach (string asmPath in candidateAssemblies)
        {
            ct.ThrowIfCancellationRequested();
            string relPath = RedactToGameRoot(asmPath, gameRoot);
            try
            {
                var fi = new FileInfo(asmPath);
                if (!fi.Exists || fi.Length <= 0 || fi.Length > MaxAssemblyFileBytes)
                {
                    lastError = $"程序集 '{relPath}' 大小超限或为空（上限 {MaxAssemblyFileBytes / (1024 * 1024)} MiB）。";
                    continue;
                }

                var attempt = TryDecompileFromAssembly(asmPath, relPath, trimmedType, trimmedMethod, maxChars, ct, sw);
                if (attempt != null)
                    return attempt;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException
                or InvalidDataException or InvalidOperationException or DecompilerException
                or ArgumentException or NotSupportedException or KeyNotFoundException or IndexOutOfRangeException)
            {
                lastError = $"读取或反编译 '{relPath}' 失败：{ex.GetType().Name}";
            }
        }

        bool hasIl2Cpp = File.Exists(Path.Combine(gameRoot, "GameAssembly.dll"));
        return new ManagedDecompileResult(
            false,
            candidateAssemblies.Count == 1 ? RedactToGameRoot(candidateAssemblies[0], gameRoot) : "",
            trimmedType,
            string.IsNullOrEmpty(trimmedMethod) ? null : trimmedMethod,
            [], "", 0, false, sw.ElapsedMilliseconds, hasIl2Cpp,
            lastError ?? $"在已扫描的 {candidateAssemblies.Count} 个托管程序集中未找到类型 '{trimmedType}'。建议先调用 ttc_search_static_symbols(scope='types') 核对准确类名。");
    }

    static ManagedDecompileResult? TryDecompileFromAssembly(
        string asmPath,
        string relPath,
        string typeQuery,
        string methodQuery,
        int maxChars,
        CancellationToken ct,
        Stopwatch sw)
    {
        using var stream = new FileStream(asmPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var peFile = new PEFile(asmPath, stream, PEStreamOptions.PrefetchEntireImage, MetadataReaderOptions.None);
        if (!peFile.Reader.HasMetadata)
            return null;

        string asmDir = Path.GetDirectoryName(asmPath) ?? "";
        using var resolver = new BoundedManagedAssemblyResolver(asmDir);

        var settings = new DecompilerSettings(LanguageVersion.Latest)
        {
            ThrowOnAssemblyResolveErrors = false,
            ShowXmlDocumentation = false,
            RemoveDeadCode = true,
            RemoveDeadStores = true,
            UsingDeclarations = false,
            DecompileMemberBodies = true
        };

        var decompiler = new CSharpDecompiler(peFile, resolver, settings)
        {
            CancellationToken = ct
        };

        var matchedType = FindTypeDefinition(decompiler.TypeSystem.MainModule, typeQuery);
        if (matchedType == null)
            return null;

        var availableMethods = matchedType.Methods
            .Where(m => !m.MetadataToken.IsNil)
            .Select(FormatMethodSignature)
            .Distinct(StringComparer.Ordinal)
            .Take(MaxOutlineMethods)
            .ToArray();

        if (string.IsNullOrEmpty(methodQuery))
        {
            // Type-level bounded decompile (helpful for small config/data classes or discovering logic)
            string rawTypeCode = decompiler.DecompileAsString(matchedType.MetadataToken);
            var (clipped, totalLines, truncated) = ClipSource(rawTypeCode, maxChars);
            string? note = truncated
                ? $"类型源码较长已按 {maxChars} 字符截断；请指定 method_name 反编译具体方法（共 {availableMethods.Length} 个方法签名已列出）。"
                : null;
            return new ManagedDecompileResult(
                true, relPath, matchedType.FullName, null, availableMethods,
                clipped, totalLines, truncated, sw.ElapsedMilliseconds, false, note);
        }

        var matchedMethods = FindMatchingMethods(matchedType, methodQuery);
        if (matchedMethods.Count == 0)
        {
            return new ManagedDecompileResult(
                false, relPath, matchedType.FullName, methodQuery, availableMethods,
                "", 0, false, sw.ElapsedMilliseconds, false,
                $"已在 '{matchedType.FullName}' 中定位类型，但未找到方法 '{methodQuery}'。请从 available_methods 中选择准确名称。");
        }

        var handles = matchedMethods
            .Take(MaxOverloadsPerCall)
            .Select(m => (EntityHandle)m.MetadataToken)
            .ToArray();

        string rawMethodCode = decompiler.DecompileAsString(handles);
        var (clippedCode, lines, wasTruncated) = ClipSource(rawMethodCode, maxChars);
        bool overloadClipped = matchedMethods.Count > MaxOverloadsPerCall;
        string? methodNote = overloadClipped
            ? $"存在 {matchedMethods.Count} 个同名重载，已反编译前 {MaxOverloadsPerCall} 个。"
            : wasTruncated
                ? $"方法源码超出 {maxChars} 字符上限已截断。"
                : null;

        return new ManagedDecompileResult(
            true,
            relPath,
            matchedType.FullName,
            matchedMethods[0].Name,
            availableMethods,
            clippedCode,
            lines,
            wasTruncated || overloadClipped,
            sw.ElapsedMilliseconds,
            false,
            methodNote);
    }

    static ITypeDefinition? FindTypeDefinition(IModule mainModule, string query)
    {
        string normalized = query.Replace('/', '+');
        ITypeDefinition? exactFull = null;
        ITypeDefinition? exactShort = null;
        ITypeDefinition? ciFull = null;
        ITypeDefinition? ciShort = null;
        ITypeDefinition? suffixMatch = null;

        foreach (var td in mainModule.TypeDefinitions)
        {
            if (td.Name == "<Module>") continue;
            string full = td.FullName;
            string reflectionFull = td.ReflectionName;

            if (string.Equals(full, query, StringComparison.Ordinal) ||
                string.Equals(reflectionFull, normalized, StringComparison.Ordinal))
            {
                exactFull = td;
                break;
            }
            if (exactShort == null && string.Equals(td.Name, query, StringComparison.Ordinal))
                exactShort = td;
            if (ciFull == null && (string.Equals(full, query, StringComparison.OrdinalIgnoreCase) ||
                                   string.Equals(reflectionFull, normalized, StringComparison.OrdinalIgnoreCase)))
                ciFull = td;
            if (ciShort == null && string.Equals(td.Name, query, StringComparison.OrdinalIgnoreCase))
                ciShort = td;
            if (suffixMatch == null &&
                (full.EndsWith("." + query, StringComparison.OrdinalIgnoreCase) ||
                 reflectionFull.EndsWith("+" + query, StringComparison.OrdinalIgnoreCase)))
                suffixMatch = td;
        }

        return exactFull ?? exactShort ?? ciFull ?? ciShort ?? suffixMatch;
    }

    static List<IMethod> FindMatchingMethods(ITypeDefinition typeDef, string methodQuery)
    {
        var exact = new List<IMethod>();
        var ci = new List<IMethod>();
        var propAccessor = new List<IMethod>();
        var partial = new List<IMethod>();

        string getterName = "get_" + methodQuery;
        string setterName = "set_" + methodQuery;

        foreach (var m in typeDef.Methods)
        {
            if (m.MetadataToken.IsNil) continue;
            if (string.Equals(m.Name, methodQuery, StringComparison.Ordinal))
                exact.Add(m);
            else if (string.Equals(m.Name, methodQuery, StringComparison.OrdinalIgnoreCase))
                ci.Add(m);
            else if (string.Equals(m.Name, getterName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(m.Name, setterName, StringComparison.OrdinalIgnoreCase))
                propAccessor.Add(m);
            else if (m.Name.Contains(methodQuery, StringComparison.OrdinalIgnoreCase))
                partial.Add(m);
        }

        if (exact.Count > 0) return exact;
        if (ci.Count > 0) return ci;
        if (propAccessor.Count > 0) return propAccessor;
        return partial;
    }

    static string FormatMethodSignature(IMethod m)
    {
        if (m.Parameters.Count == 0)
            return $"{m.Name}()";
        var sb = new StringBuilder();
        sb.Append(m.Name).Append('(');
        for (int i = 0; i < m.Parameters.Count; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(m.Parameters[i].Type.Name);
        }
        sb.Append(')');
        return sb.ToString();
    }

    static (string Clipped, int TotalLines, bool Truncated) ClipSource(string source, int maxChars)
    {
        if (string.IsNullOrEmpty(source))
            return ("", 0, false);

        int totalLines = 1;
        for (int i = 0; i < source.Length; i++)
            if (source[i] == '\n') totalLines++;

        if (source.Length <= maxChars)
            return (source.TrimEnd(), totalLines, false);

        int cut = source.LastIndexOf('\n', Math.Min(maxChars, source.Length - 1));
        if (cut < maxChars / 2) cut = maxChars;
        return (source[..cut].TrimEnd() + "\n// ... [truncated by TTC reverse-recon budget]", totalLines, true);
    }

    static List<string> ResolveCandidateAssemblies(string normalizedExe, string gameRoot, string? requestedAssembly)
    {
        var results = new List<string>();
        string normalizedRoot = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootPrefix = normalizedRoot + Path.DirectorySeparatorChar;

        if (!string.IsNullOrWhiteSpace(requestedAssembly))
        {
            string cleaned = requestedAssembly.Replace('/', Path.DirectorySeparatorChar).TrimStart(Path.DirectorySeparatorChar);
            // 1. Direct relative path under gameRoot
            string direct = Path.GetFullPath(Path.Combine(normalizedRoot, cleaned));
            if (direct.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase) &&
                File.Exists(direct) &&
                direct.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                SavePaths.CheckLinks(direct);
                if (HasRealManagedMetadata(direct))
                {
                    results.Add(direct);
                    return results;
                }
            }

            // 2. Match by filename inside standard managed directories (filter BEFORE maxCount truncation!)
            string targetFileName = Path.GetFileName(cleaned);
            foreach (string candidate in DiscoverManagedAssemblyPaths(normalizedExe, normalizedRoot, maxCount: 64, includeSystemFallback: true, exactFileName: targetFileName))
            {
                if (string.Equals(Path.GetFileName(candidate), targetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(candidate);
                    return results;
                }
            }
            return results;
        }

        return DiscoverManagedAssemblyPaths(normalizedExe, normalizedRoot, maxCount: 10);
    }

    static List<string> DiscoverManagedAssemblyPaths(
        string normalizedExe,
        string gameRoot,
        int maxCount,
        bool includeSystemFallback = false,
        string? exactFileName = null)
    {
        var searchDirs = new List<string>();
        string? exeDir = Path.GetDirectoryName(normalizedExe);
        if (!string.IsNullOrWhiteSpace(exeDir) && Directory.Exists(exeDir))
            searchDirs.Add(exeDir);
        if (!string.Equals(exeDir, gameRoot, StringComparison.OrdinalIgnoreCase) && Directory.Exists(gameRoot))
            searchDirs.Add(gameRoot);

        // Unity *_Data/Managed and Godot .godot/mono or data_*
        try
        {
            string? unity = BinaryProtectionInspector.FindUnityDataDirectory(gameRoot, normalizedExe);
            foreach (string sub in Directory.EnumerateDirectories(gameRoot).Order(StringComparer.OrdinalIgnoreCase))
            {
                if ((File.GetAttributes(sub) & FileAttributes.ReparsePoint) != 0) continue;
                string name = Path.GetFileName(sub);
                if (string.Equals(sub, unity, StringComparison.OrdinalIgnoreCase))
                {
                    string managed = Path.Combine(sub, "Managed");
                    if (Directory.Exists(managed) && (File.GetAttributes(managed) & FileAttributes.ReparsePoint) == 0)
                        searchDirs.Insert(0, managed);
                }
                else if (name.StartsWith("data_", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("Managed", StringComparison.OrdinalIgnoreCase))
                {
                    searchDirs.Add(sub);
                }
            }
        }
        catch { }

        string exeStem = Path.GetFileNameWithoutExtension(normalizedExe);
        var scored = new List<(string Path, int Priority, long Size)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string dir in searchDirs)
        {
            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(dir, "*.dll", SearchOption.TopDirectoryOnly); }
            catch { continue; }

            foreach (string dll in files)
            {
                if (!seen.Add(dll)) continue;
                try
                {
                    if ((File.GetAttributes(dll) & FileAttributes.ReparsePoint) != 0) continue;
                }
                catch { continue; }
                string fname = Path.GetFileName(dll);
                if (!string.IsNullOrEmpty(exactFileName)
                    && !string.Equals(fname, exactFileName, StringComparison.OrdinalIgnoreCase))
                    continue;
                bool isSystem = IsLikelySystemAssembly(fname);
                if (isSystem && !includeSystemFallback)
                    continue;

                long len;
                try { len = new FileInfo(dll).Length; }
                catch { continue; }
                if (len <= 0 || len > MaxAssemblyFileBytes) continue;
                if (!HasRealManagedMetadata(dll)) continue;

                int prio = 50;
                if (string.Equals(fname, "Assembly-CSharp.dll", StringComparison.OrdinalIgnoreCase)) prio = 0;
                else if (string.Equals(fname, "Assembly-CSharp-firstpass.dll", StringComparison.OrdinalIgnoreCase)) prio = 1;
                else if (string.Equals(Path.GetFileNameWithoutExtension(fname), exeStem, StringComparison.OrdinalIgnoreCase)) prio = 2;
                else if (isSystem) prio = 200;

                scored.Add((dll, prio, len));
            }
        }

        return scored
            .OrderBy(x => x.Priority)
            .ThenByDescending(x => x.Size)
            .ThenBy(x => x.Path, StringComparer.Ordinal)
            .Take(maxCount)
            .Select(x => x.Path)
            .ToList();
    }

    static bool IsLikelySystemAssembly(string fileName)
    {
        foreach (string prefix in SystemAssemblyPrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool HasRealManagedMetadata(string dllPath)
    {
        try
        {
            using var fs = new FileStream(dllPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return false;
            var md = pe.GetMetadataReader();
            // Require at least one non-empty method body RVA (rules out native DLLs & pure stub/reference assemblies)
            int checkedCount = 0;
            foreach (var mh in md.MethodDefinitions)
            {
                var m = md.GetMethodDefinition(mh);
                if (m.RelativeVirtualAddress != 0)
                    return true;
                if (++checkedCount >= 64)
                    break;
            }
            return md.TypeDefinitions.Count > 1;
        }
        catch
        {
            return false;
        }
    }

    static string RedactToGameRoot(string fullPath, string gameRoot)
    {
        string normRoot = Path.GetFullPath(gameRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normFull = Path.GetFullPath(fullPath);
        if (normFull.StartsWith(normRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            return normFull[(normRoot.Length + 1)..].Replace('\\', '/');
        return Path.GetFileName(normFull);
    }

    /// <summary>
    /// Strictly sandboxed assembly resolver that ONLY reads sibling DLLs inside the inspected assembly's own
    /// directory. Never probes GAC, runtime directories, or arbitrary disk paths, and disposes all streams on exit.
    /// </summary>
    sealed class BoundedManagedAssemblyResolver(string baseDirectory) : IAssemblyResolver, IDisposable
    {
        const int MaxResolvedSiblings = 64;
        const long MaxTotalResolvedBytes = 128L * 1024 * 1024;
        readonly ConcurrentDictionary<string, PEFile?> cache = new(StringComparer.OrdinalIgnoreCase);
        readonly List<IDisposable> disposables = [];
        readonly object gate = new();
        int resolvedSiblings;
        long totalResolvedBytes;

        public IDisposable BeginSnapshot() => NoopDisposable.Instance;

        sealed class NoopDisposable : IDisposable
        {
            public static readonly NoopDisposable Instance = new();
            public void Dispose() { }
        }

        public MetadataFile? Resolve(IAssemblyReference reference)
        {
            if (reference == null || string.IsNullOrWhiteSpace(reference.Name) || string.IsNullOrWhiteSpace(baseDirectory))
                return null;

            string safeName = Path.GetFileName(reference.Name);
            if (string.IsNullOrWhiteSpace(safeName) || safeName.Contains("..", StringComparison.Ordinal))
                return null;

            return cache.GetOrAdd(safeName, name => TryOpenSibling(name + ".dll"));
        }

        public Task<MetadataFile?> ResolveAsync(IAssemblyReference reference) =>
            Task.FromResult(Resolve(reference));

        public MetadataFile? ResolveModule(MetadataFile mainModule, string moduleName)
        {
            if (string.IsNullOrWhiteSpace(moduleName) || string.IsNullOrWhiteSpace(baseDirectory))
                return null;
            string safeName = Path.GetFileName(moduleName);
            if (string.IsNullOrWhiteSpace(safeName) || safeName.Contains("..", StringComparison.Ordinal))
                return null;
            return cache.GetOrAdd("mod:" + safeName, _ => TryOpenSibling(safeName));
        }

        public Task<MetadataFile?> ResolveModuleAsync(MetadataFile mainModule, string moduleName) =>
            Task.FromResult(ResolveModule(mainModule, moduleName));

        PEFile? TryOpenSibling(string fileName)
        {
            try
            {
                string full = Path.GetFullPath(Path.Combine(baseDirectory, fileName));
                string prefix = Path.GetFullPath(baseDirectory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                    + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return null;
                var fi = new FileInfo(full);
                if (!fi.Exists || (fi.Attributes & FileAttributes.ReparsePoint) != 0 || fi.Length <= 0 || fi.Length > MaxAssemblyFileBytes)
                    return null;

                lock (gate)
                {
                    if (resolvedSiblings >= MaxResolvedSiblings || totalResolvedBytes + fi.Length > MaxTotalResolvedBytes)
                        return null;
                    resolvedSiblings++;
                    totalResolvedBytes += fi.Length;
                }

                var fs = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                try
                {
                    var pe = new PEFile(full, fs, PEStreamOptions.Default, MetadataReaderOptions.None);
                    lock (gate)
                    {
                        disposables.Add(pe);
                        disposables.Add(fs);
                    }
                    return pe;
                }
                catch
                {
                    fs.Dispose();
                    lock (gate)
                    {
                        resolvedSiblings = Math.Max(0, resolvedSiblings - 1);
                        totalResolvedBytes = Math.Max(0, totalResolvedBytes - fi.Length);
                    }
                    return null;
                }
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                foreach (var d in disposables)
                {
                    try { d.Dispose(); } catch { }
                }
                disposables.Clear();
            }
            cache.Clear();
        }
    }
}
