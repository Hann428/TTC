// SPDX-License-Identifier: GPL-3.0-or-later
using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text;

namespace CheatL.Core;

public sealed record StaticSchemaField(string Name, string TypeName, bool IsStatic);

public sealed record StaticSchemaClass(
    string FullName,
    string SimpleName,
    string BaseType,
    bool HasStaticSingleton,
    int PriorityScore,
    IReadOnlyList<StaticSchemaField> Fields);

public sealed record StaticSchemaWrapper(
    string FullName,
    string SimpleName,
    string PrimaryScalarField,
    string PrimaryScalarType);

public sealed record StaticSchemaSummary(
    string SourceAssembly,
    int TotalTypesScanned,
    IReadOnlyList<StaticSchemaClass> TopClasses,
    IReadOnlyList<StaticSchemaWrapper> WrapperClasses)
{
    public static StaticSchemaSummary Empty { get; } = new("", 0, [], []);
    public bool HasData => TopClasses.Count > 0 || WrapperClasses.Count > 0;

    public string FormatForPrompt(int maxChars = 2600)
    {
        if (!HasData) return "";
        var sb = new StringBuilder(Math.Min(maxChars, 2800));
        if (WrapperClasses.Count > 0)
        {
            sb.Append("WRAPPERS: ");
            bool first = true;
            foreach (var w in WrapperClasses.Take(10))
            {
                if (!first) sb.Append("; ");
                sb.Append(w.SimpleName).Append('{').Append(w.PrimaryScalarType).Append(' ').Append(w.PrimaryScalarField).Append('}');
                first = false;
            }
            sb.Append('\n');
        }
        sb.Append("CLASSES:\n");
        foreach (var c in TopClasses)
        {
            string line = $"{(c.HasStaticSingleton ? "[S] " : "")}{c.FullName} : {c.BaseType} {{ {string.Join(", ", c.Fields.Take(12).Select(f => $"{(f.IsStatic ? "static " : "")}{f.TypeName} {f.Name}"))} }}\n";
            if (sb.Length + line.Length > maxChars) break;
            sb.Append(line);
        }
        return sb.ToString().TrimEnd();
    }
}

/// <summary>
/// Strictly offline, read-only .NET/Mono PE metadata reader (<c>System.Reflection.Metadata</c>)
/// that extracts a compact gameplay class-graph and custom scalar wrapper summary from a game's
/// Managed assemblies in &lt;50 ms without loading or executing any game code or touching process memory.
/// </summary>
public static class StaticSchemaSummaryExtractor
{
    const long MaxAssemblyBytes = 64_000_000;

    static readonly string[] FrameworkDllPrefixes =
    [
        "System", "Microsoft", "mscorlib", "netstandard", "Mono.", "Unity", "UnityEngine", "UnityEditor",
        "Newtonsoft", "DOTween", "DemiLib", "Sirenix", "FMOD", "Cinemachine", "TextMeshPro", "TMPro",
        "UniTask", "Cysharp", "Spine", "MoreMountains", "Lofelt", "Steamworks", "com.rlabrecque",
        "Photon", "Mirror", "FishNet", "LiteNetLib", "Google.", "Firebase", "Sentry", "NLog",
        "I2", "Rewired", "InControl", "AstarPathfinding", "BehaviorDesigner", "PlayMaker", "NodeCanvas",
        "VContainer", "Zenject", "Extenject", "Autofac", "R3", "UniRx", "MessagePack", "MemoryPack",
        "MemoryPack", "NaughtyAttributes", "Odin", "TriInspector", "FMODUnity", "FMODUnityResonance"
    ];

    static readonly string[] SkipClassFragments =
    [
        "Audio", "Sound", "Sfx", "Bgm", "Music", "Shader", "Material", "Particle", "Vfx", "Tween",
        "Animator", "Animation", "Sprite", "Texture", "Mesh", "Renderer", "Camera", "Light", "Shadow",
        "Collider", "Canvas", "Tooltip", "Tutorial", "Dialogue", "Localization", "Localize", "Font",
        "Cursor", "InputAction", "Analytics", "Telemetry", "Crash", "Logger", "LogManager", "Feedback",
        "Vibration", "Haptic", "Steam", "Achievement", "Credits", "Splash", "Intro", "LoadingScreen"
    ];

    static readonly string[] HighValueClassTokens =
    [
        "player", "hero", "character", "money", "gold", "currency", "wallet", "treasury",
        "health", "hp", "vital", "mana", "mp", "stamina", "energy", "shield", "armor",
        "inventory", "bag", "backpack", "warehouse", "storage", "store", "shop", "resource",
        "stats", "stat", "attribute", "ability", "skill", "combat", "battle", "campaign",
        "career", "save", "profile", "economy", "party", "unit", "weapon", "ammo", "dice", "relic", "deck"
    ];

    static readonly HashSet<string> PrimaryWrapperScalarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "value", "currentvalue", "internalvalue", "rawvalue", "number", "currentnumber", "num", "amount", "count", "val", "current", "cur"
    };

    static readonly HashSet<string> DistinctGameplayScalarNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "health", "hp", "maxhealth", "maxhp", "mana", "mp", "stamina", "shield", "armor",
        "gold", "money", "coins", "ammo", "damage", "attack", "defense", "speed", "level", "exp", "xp"
    };

    static readonly HashSet<string> PrimitiveNumericTypes = new(StringComparer.Ordinal)
    {
        "Int32", "UInt32", "Int64", "UInt64", "Single", "Double", "Int16", "UInt16", "Byte", "SByte", "Decimal"
    };

    public static string? FindManagedAssemblyForGameExecutable(string? executablePath) =>
        FindManagedAssembliesForGameExecutable(executablePath).FirstOrDefault();

    public static IReadOnlyList<string> FindManagedAssembliesForGameExecutable(string? executablePath, int maxAssemblies = 6)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return [];
        string? gameDir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return [];

        string exeStem = Path.GetFileNameWithoutExtension(executablePath);
        var dataCandidates = new List<string>(4);
        string exactData = Path.Combine(gameDir, exeStem + "_Data", "Managed");
        if (Directory.Exists(exactData)) dataCandidates.Add(exactData);
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(gameDir, "*_Data", SearchOption.TopDirectoryOnly))
            {
                string m = Path.Combine(dir, "Managed");
                if (Directory.Exists(m) && !dataCandidates.Contains(m, StringComparer.OrdinalIgnoreCase))
                    dataCandidates.Add(m);
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }

        foreach (string managedDir in dataCandidates)
        {
            var found = new List<string>(maxAssemblies);
            string mainDll = Path.Combine(managedDir, "Assembly-CSharp.dll");
            if (File.Exists(mainDll)) found.Add(mainDll);

            try
            {
                foreach (string studioDll in Directory.EnumerateFiles(managedDir, "*.dll", SearchOption.TopDirectoryOnly)
                    .Where(p => !IsFrameworkDll(Path.GetFileName(p))
                        && !string.Equals(p, mainDll, StringComparison.OrdinalIgnoreCase))
                    .OrderByDescending(p => new FileInfo(p).Length))
                {
                    if (found.Count >= maxAssemblies) break;
                    found.Add(studioDll);
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }

            if (found.Count > 0) return found;
        }
        return [];
    }

    public static string? FindIl2CppMetadataForGameExecutable(string? executablePath)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return null;
        string? gameDir = Path.GetDirectoryName(executablePath);
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir)) return null;

        string exeStem = Path.GetFileNameWithoutExtension(executablePath);
        string exactMeta = Path.Combine(gameDir, exeStem + "_Data", "il2cpp_data", "Metadata", "global-metadata.dat");
        if (File.Exists(exactMeta)) return exactMeta;

        try
        {
            foreach (string dir in Directory.EnumerateDirectories(gameDir, "*_Data", SearchOption.TopDirectoryOnly))
            {
                string meta = Path.Combine(dir, "il2cpp_data", "Metadata", "global-metadata.dat");
                if (File.Exists(meta)) return meta;
            }
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        return null;
    }

    /// <summary>
    /// Unified offline static schema extraction for both Unity Mono (merging Assembly-CSharp.dll
    /// and up to 5 largest studio gameplay assemblies) and Unity IL2CPP (global-metadata.dat v24–v31).
    /// </summary>
    public static StaticSchemaSummary ExtractForGameExecutable(string? executablePath, int maxClasses = 36, int maxWrappers = 12)
    {
        if (string.IsNullOrWhiteSpace(executablePath)) return StaticSchemaSummary.Empty;

        var monoAssemblies = FindManagedAssembliesForGameExecutable(executablePath, maxAssemblies: 6);
        if (monoAssemblies.Count > 0)
            return ExtractFromAssemblies(monoAssemblies, maxClasses, maxWrappers);

        string? il2cppMeta = FindIl2CppMetadataForGameExecutable(executablePath);
        if (!string.IsNullOrEmpty(il2cppMeta))
            return ExtractFromIl2CppMetadata(il2cppMeta, maxClasses, maxWrappers);

        return StaticSchemaSummary.Empty;
    }

    public static StaticSchemaSummary ExtractFromAssemblies(IReadOnlyList<string> assemblyPaths, int maxClasses = 36, int maxWrappers = 12)
    {
        if (assemblyPaths.Count == 0) return StaticSchemaSummary.Empty;
        if (assemblyPaths.Count == 1) return ExtractFromAssembly(assemblyPaths[0], maxClasses, maxWrappers);

        var allClasses = new List<StaticSchemaClass>(maxClasses * 2);
        var allWrappers = new List<StaticSchemaWrapper>(maxWrappers * 2);
        var seenClass = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenWrapper = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int totalTypes = 0;
        var names = new List<string>(assemblyPaths.Count);

        foreach (string path in assemblyPaths)
        {
            var part = ExtractFromAssembly(path, maxClasses, maxWrappers);
            if (!part.HasData) continue;
            totalTypes += part.TotalTypesScanned;
            names.Add(part.SourceAssembly);
            foreach (var c in part.TopClasses)
            {
                if (seenClass.Add(c.FullName)) allClasses.Add(c);
            }
            foreach (var w in part.WrapperClasses)
            {
                if (seenWrapper.Add(w.FullName)) allWrappers.Add(w);
            }
        }

        if (allClasses.Count == 0 && allWrappers.Count == 0)
            return StaticSchemaSummary.Empty;

        return new StaticSchemaSummary(
            string.Join("+", names.Take(3)),
            totalTypes,
            allClasses.OrderByDescending(static c => c.PriorityScore).ThenBy(static c => c.FullName, StringComparer.Ordinal).Take(Math.Clamp(maxClasses, 4, 64)).ToArray(),
            allWrappers.OrderBy(static w => w.SimpleName, StringComparer.Ordinal).Take(Math.Clamp(maxWrappers, 2, 24)).ToArray());
    }

    readonly record struct Il2CppMetaLayout(int HeaderSections, int TypeStride, int FieldStartOffset, int FieldCountOffset, int FieldStride, bool RequireExactHeaderBoundary = false);

    static readonly Il2CppMetaLayout[] Il2CppV24Layouts =
    [
        new(33, 104, 48, 84, 16),
        new(33, 100, 44, 80, 12),
        new(32, 92, 36, 72, 12),
        new(31, 92, 36, 72, 12, RequireExactHeaderBoundary: true),
    ];
    static readonly Il2CppMetaLayout[] Il2CppV27To31Layouts = [new(31, 88, 32, 68, 12)];

    /// <summary>
    /// Strictly read-only offline extractor for Unity IL2CPP <c>global-metadata.dat</c> (v24/v27/v29/v31).
    /// Extracts top gameplay classes, field names, singleton hints, and custom scalar wrapper candidates
    /// without executing game code or reading process memory.
    /// </summary>
    public static StaticSchemaSummary ExtractFromIl2CppMetadata(string metadataPath, int maxClasses = 36, int maxWrappers = 12)
    {
        if (string.IsNullOrWhiteSpace(metadataPath) || !File.Exists(metadataPath))
            return StaticSchemaSummary.Empty;
        try
        {
            var fi = new FileInfo(metadataPath);
            if (fi.Length < 256 || fi.Length > MaxAssemblyBytes)
                return StaticSchemaSummary.Empty;

            byte[] data = File.ReadAllBytes(metadataPath);
            if (BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(0, 4)) != 0xFAB11BAFu)
                return StaticSchemaSummary.Empty;

            int version = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(4, 4));
            var layouts = version switch
            {
                24 => Il2CppV24Layouts,
                27 or 29 or 31 => Il2CppV27To31Layouts,
                _ => null
            };
            if (layouts == null) return StaticSchemaSummary.Empty;

            foreach (var layout in layouts)
            {
                if (TryExtractIl2CppWithLayout(data, layout, Path.GetFileName(metadataPath), maxClasses, maxWrappers, out var summary))
                    return summary;
            }
            return StaticSchemaSummary.Empty;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            return StaticSchemaSummary.Empty;
        }
    }

    static bool TryExtractIl2CppWithLayout(
        byte[] data,
        Il2CppMetaLayout layout,
        string sourceName,
        int maxClasses,
        int maxWrappers,
        out StaticSchemaSummary summary)
    {
        summary = StaticSchemaSummary.Empty;
        int headerSize = 8 + layout.HeaderSections * 8;
        if (data.Length < headerSize) return false;

        var secOff = new int[layout.HeaderSections];
        var secLen = new int[layout.HeaderSections];
        int minNonEmpty = int.MaxValue;
        for (int i = 0; i < layout.HeaderSections; i++)
        {
            int o = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(8 + i * 8, 4));
            int l = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(12 + i * 8, 4));
            if (o < 0 || l < 0 || o > data.Length - l || (l > 0 && o < headerSize)) return false;
            if (l > 0 && o < minNonEmpty) minNonEmpty = o;
            secOff[i] = o;
            secLen[i] = l;
        }
        if (layout.RequireExactHeaderBoundary && minNonEmpty != headerSize) return false;

        const int StringsSec = 2, FieldsSec = 11, TypesSec = 19;
        int strOff = secOff[StringsSec], strLen = secLen[StringsSec];
        int fldOff = secOff[FieldsSec], fldLen = secLen[FieldsSec];
        int typOff = secOff[TypesSec], typLen = secLen[TypesSec];
        if (strLen == 0 || typLen == 0 || typLen % layout.TypeStride != 0 || fldLen % layout.FieldStride != 0)
            return false;

        int typeCount = typLen / layout.TypeStride;
        int fieldCount = fldLen / layout.FieldStride;
        if (typeCount <= 0 || typeCount > 400_000 || fieldCount > 2_000_000)
            return false;

        string? ReadStr(int idx)
        {
            if (idx < 0 || idx >= strLen) return null;
            var span = data.AsSpan(strOff + idx, Math.Min(strLen - idx, 160));
            int nul = span.IndexOf((byte)0);
            if (nul < 0) return null;
            if (nul == 0) return "";
            for (int k = 0; k < nul; k++)
            {
                if (span[k] < 0x20 && span[k] != 0) return null;
            }
            return Encoding.UTF8.GetString(span[..nul]);
        }

        // Quick structural sanity check on first 8 types (token kind 0x02 at row + TypeStride - 4)
        int probeCount = Math.Min(typeCount, 8);
        for (int i = 0; i < probeCount; i++)
        {
            int row = typOff + i * layout.TypeStride;
            uint tok = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(row + layout.TypeStride - 4, 4));
            if ((tok >> 24) != 0x02u || (tok & 0x00FFFFFFu) == 0) return false;
        }

        var candidates = new List<StaticSchemaClass>();
        var wrappers = new List<StaticSchemaWrapper>();
        int totalUserTypes = 0;

        for (int i = 0; i < typeCount; i++)
        {
            int row = typOff + i * layout.TypeStride;
            uint tok = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(row + layout.TypeStride - 4, 4));
            if ((tok >> 24) != 0x02u) return false;

            string? name = ReadStr(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(row, 4)));
            string? ns = ReadStr(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(row + 4, 4)));
            if (string.IsNullOrEmpty(name) || ns == null) return false;
            if (name.StartsWith('<') || name.Contains("<>c", StringComparison.Ordinal)) continue;
            if (IsIl2CppFrameworkNamespace(ns)) continue;

            int fStart = BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(row + layout.FieldStartOffset, 4));
            int fCnt = BinaryPrimitives.ReadUInt16LittleEndian(data.AsSpan(row + layout.FieldCountOffset, 2));
            if (fCnt == 0) continue;
            if (fStart < 0 || fStart > fieldCount - fCnt) return false;

            totalUserTypes++;
            string full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
            if (ShouldSkipClass(full)) continue;

            var fields = new List<StaticSchemaField>(Math.Min(fCnt, 18));
            bool hasSingleton = false;
            bool isEnum = false;
            int distinctScalars = 0;
            string? primaryScalarName = null;

            for (int j = 0; j < fCnt; j++)
            {
                int fRow = fldOff + (fStart + j) * layout.FieldStride;
                string? rawFn = ReadStr(BinaryPrimitives.ReadInt32LittleEndian(data.AsSpan(fRow, 4)));
                if (string.IsNullOrEmpty(rawFn)) continue;
                if (rawFn == "value__") { isEnum = true; break; }
                string fn = CleanFieldName(rawFn);
                if (fn.Length == 0) continue;

                string lowFn = fn.TrimStart('_').ToLowerInvariant();
                if (lowFn.StartsWith("m_", StringComparison.Ordinal)) lowFn = lowFn[2..];
                if (lowFn is "instance" or "current" or "shared" or "singleton" or "main")
                    hasSingleton = true;
                if (DistinctGameplayScalarNames.Contains(lowFn))
                    distinctScalars++;
                if (primaryScalarName == null && PrimaryWrapperScalarNames.Contains(lowFn))
                    primaryScalarName = fn;

                if (fields.Count < 18)
                    fields.Add(new(fn, "val", IsStatic: lowFn is "instance" or "current" or "shared" or "singleton"));
            }

            if (isEnum || fields.Count == 0) continue;

            if (primaryScalarName != null && distinctScalars < 2 && fCnt <= 8
                && (name.EndsWith("Number", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Value", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Stat", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Counter", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Holder", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Variable", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Property", StringComparison.OrdinalIgnoreCase)
                    || name.EndsWith("Amount", StringComparison.OrdinalIgnoreCase)))
            {
                wrappers.Add(new(full, name, primaryScalarName, "scalar"));
            }

            int score = ScoreClass(full, name, hasSingleton, fields);
            if (score >= 15)
                candidates.Add(new(full, name, "Il2Cpp", hasSingleton, score, fields));
        }

        summary = new StaticSchemaSummary(
            sourceName,
            totalUserTypes,
            candidates.OrderByDescending(static c => c.PriorityScore).ThenBy(static c => c.FullName, StringComparer.Ordinal).Take(Math.Clamp(maxClasses, 4, 64)).ToArray(),
            wrappers.OrderBy(static w => w.SimpleName, StringComparer.Ordinal).Take(Math.Clamp(maxWrappers, 2, 24)).ToArray());
        return true;
    }

    static bool IsIl2CppFrameworkNamespace(string ns)
    {
        if (string.IsNullOrEmpty(ns)) return false;
        foreach (string prefix in FrameworkDllPrefixes)
        {
            string clean = prefix.TrimEnd('.');
            if (ns.Equals(clean, StringComparison.OrdinalIgnoreCase)
                || ns.StartsWith(clean + ".", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public static StaticSchemaSummary ExtractFromAssembly(string assemblyPath, int maxClasses = 36, int maxWrappers = 12)
    {
        if (string.IsNullOrWhiteSpace(assemblyPath) || !File.Exists(assemblyPath))
            return StaticSchemaSummary.Empty;
        var fi = new FileInfo(assemblyPath);
        if (fi.Length <= 0 || fi.Length > MaxAssemblyBytes)
            return StaticSchemaSummary.Empty;

        try
        {
            using var fs = File.OpenRead(assemblyPath);
            using var pe = new PEReader(fs);
            if (!pe.HasMetadata) return StaticSchemaSummary.Empty;
            var md = pe.GetMetadataReader();
            var provider = new CompactTypeProvider();

            var wrappers = new List<StaticSchemaWrapper>();
            var candidates = new List<StaticSchemaClass>();
            int totalTypes = 0;

            foreach (var th in md.TypeDefinitions)
            {
                var td = md.GetTypeDefinition(th);
                string name = md.GetString(td.Name);
                if (string.IsNullOrEmpty(name) || name.StartsWith('<') || name.Contains("<>c", StringComparison.Ordinal))
                    continue;
                if ((td.Attributes & TypeAttributes.Interface) != 0)
                    continue;

                totalTypes++;
                string ns = md.GetString(td.Namespace);
                string full = string.IsNullOrEmpty(ns) ? name : $"{ns}.{name}";
                string baseType = td.BaseType.IsNil ? "" : ReadEntityName(md, td.BaseType);
                if (string.Equals(baseType, "Enum", StringComparison.Ordinal) || string.Equals(baseType, "MulticastDelegate", StringComparison.Ordinal))
                    continue;

                if (ShouldSkipClass(full)) continue;

                var fields = new List<StaticSchemaField>();
                bool hasStaticSingleton = false;
                int distinctGameplayScalars = 0;
                string? primaryScalarName = null;
                string? primaryScalarType = null;

                foreach (var fh in td.GetFields())
                {
                    var fd = md.GetFieldDefinition(fh);
                    if ((fd.Attributes & FieldAttributes.Literal) != 0) continue;
                    string fn = CleanFieldName(md.GetString(fd.Name));
                    if (string.IsNullOrEmpty(fn)) continue;
                    bool isStatic = (fd.Attributes & FieldAttributes.Static) != 0;
                    string ft;
                    try { ft = fd.DecodeSignature(provider, null); }
                    catch { continue; }

                    if (isStatic && (fn.Contains("instance", StringComparison.OrdinalIgnoreCase)
                        || fn.Equals("current", StringComparison.OrdinalIgnoreCase)
                        || fn.Equals("shared", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(ft, name, StringComparison.Ordinal)))
                    {
                        hasStaticSingleton = true;
                    }

                    if (!isStatic && PrimitiveNumericTypes.Contains(ft))
                    {
                        string lowFn = fn.TrimStart('_').ToLowerInvariant();
                        if (lowFn.StartsWith("m_", StringComparison.Ordinal)) lowFn = lowFn[2..];
                        if (DistinctGameplayScalarNames.Contains(lowFn))
                            distinctGameplayScalars++;
                        if (primaryScalarName == null && PrimaryWrapperScalarNames.Contains(lowFn))
                        {
                            primaryScalarName = fn;
                            primaryScalarType = ft;
                        }
                    }

                    if (fields.Count < 18)
                        fields.Add(new(fn, ft, isStatic));
                }

                if (fields.Count == 0) continue;

                if (primaryScalarName != null && distinctGameplayScalars < 2
                    && (name.EndsWith("Number", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Value", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Stat", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Counter", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Holder", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Variable", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Property", StringComparison.OrdinalIgnoreCase)
                        || name.EndsWith("Amount", StringComparison.OrdinalIgnoreCase)))
                {
                    wrappers.Add(new(full, name, primaryScalarName, primaryScalarType!));
                }

                int score = ScoreClass(full, name, hasStaticSingleton, fields);
                if (score >= 15)
                {
                    candidates.Add(new(full, name, baseType, hasStaticSingleton, score, fields));
                }
            }

            var topClasses = candidates
                .OrderByDescending(static c => c.PriorityScore)
                .ThenBy(static c => c.FullName, StringComparer.Ordinal)
                .Take(Math.Clamp(maxClasses, 4, 64))
                .ToArray();
            var topWrappers = wrappers
                .OrderBy(static w => w.SimpleName, StringComparer.Ordinal)
                .Take(Math.Clamp(maxWrappers, 2, 24))
                .ToArray();

            return new(Path.GetFileName(assemblyPath), totalTypes, topClasses, topWrappers);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or BadImageFormatException or InvalidOperationException)
        {
            return StaticSchemaSummary.Empty;
        }
    }

    static bool IsFrameworkDll(string fileName)
    {
        foreach (string prefix in FrameworkDllPrefixes)
        {
            if (fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static bool ShouldSkipClass(string fullName)
    {
        foreach (string bad in SkipClassFragments)
        {
            if (fullName.Contains(bad, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    static int ScoreClass(string fullName, string simpleName, bool hasStaticSingleton, List<StaticSchemaField> fields)
    {
        int score = hasStaticSingleton ? 35 : 0;
        string low = fullName.ToLowerInvariant();
        foreach (string tok in HighValueClassTokens)
        {
            if (low.Contains(tok, StringComparison.Ordinal))
                score += 20;
        }
        score += Math.Max(0, RuntimePriorGuide.Default.ScoreOwnerTopologyBoost("unity_mono", simpleName));

        int gameplayFields = 0;
        foreach (var f in fields)
        {
            string fl = f.Name.ToLowerInvariant();
            if (fl.Contains("health", StringComparison.Ordinal) || fl.Contains("hp", StringComparison.Ordinal)
                || fl.Contains("money", StringComparison.Ordinal) || fl.Contains("gold", StringComparison.Ordinal)
                || fl.Contains("mana", StringComparison.Ordinal) || fl.Contains("resource", StringComparison.Ordinal)
                || fl.Contains("currency", StringComparison.Ordinal) || fl.Contains("inventory", StringComparison.Ordinal)
                || fl.Contains("stamina", StringComparison.Ordinal) || fl.Contains("shield", StringComparison.Ordinal)
                || fl.Contains("ammo", StringComparison.Ordinal) || fl.Contains("level", StringComparison.Ordinal)
                || fl.Contains("exp", StringComparison.Ordinal) || fl.Contains("rnumber", StringComparison.Ordinal))
            {
                gameplayFields++;
            }
        }
        score += Math.Min(gameplayFields, 5) * 10;
        return score;
    }

    static string CleanFieldName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        if (raw.StartsWith('<'))
        {
            int end = raw.IndexOf(">k__BackingField", StringComparison.Ordinal);
            return end > 1 ? raw[1..end] : "";
        }
        return raw.Trim();
    }

    static string ReadEntityName(MetadataReader md, EntityHandle h) => h.Kind switch
    {
        HandleKind.TypeDefinition => md.GetString(md.GetTypeDefinition((TypeDefinitionHandle)h).Name),
        HandleKind.TypeReference => md.GetString(md.GetTypeReference((TypeReferenceHandle)h).Name),
        _ => ""
    };

    sealed class CompactTypeProvider : ISignatureTypeProvider<string, object?>
    {
        public string GetPrimitiveType(PrimitiveTypeCode typeCode) => typeCode.ToString();
        public string GetTypeFromDefinition(MetadataReader reader, TypeDefinitionHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeDefinition(handle).Name);
        public string GetTypeFromReference(MetadataReader reader, TypeReferenceHandle handle, byte rawTypeKind) => reader.GetString(reader.GetTypeReference(handle).Name);
        public string GetSZArrayType(string elementType) => elementType + "[]";
        public string GetGenericInstantiation(string genericType, ImmutableArray<string> typeArguments)
        {
            int tick = genericType.IndexOf('`');
            string stem = tick > 0 ? genericType[..tick] : genericType;
            return $"{stem}<{string.Join(",", typeArguments)}>";
        }
        public string GetArrayType(string elementType, ArrayShape shape) => elementType + "[,]";
        public string GetByReferenceType(string elementType) => elementType;
        public string GetFunctionPointerType(MethodSignature<string> signature) => "fn";
        public string GetGenericMethodParameter(object? genericContext, int index) => $"M{index}";
        public string GetGenericTypeParameter(object? genericContext, int index) => $"T{index}";
        public string GetModifiedType(string modifier, string unmodifiedType, bool isRequired) => unmodifiedType;
        public string GetPinnedType(string elementType) => elementType;
        public string GetPointerType(string elementType) => elementType + "*";
        public string GetTypeFromSpecification(MetadataReader reader, object? genericContext, TypeSpecificationHandle handle, byte rawTypeKind) => "Spec";
    }
}
