// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.GodotProbe.Unity;

public enum UnityMetadataStatus
{
    Parsed,
    EncryptedOrUnsupported,
    InvalidManagedAssembly,
    FileUnavailable,
    SizeLimitExceeded,
}

public sealed record UnityMetadataField(string Name, string? ValueType, int? TypeIndex,
    bool? IsStatic, bool? IsLiteral, bool? IsReadOnly)
{
    public string? DeclaringType { get; init; }
    public bool IsInherited { get; init; }
    public string? DeclaredTypeName { get; init; }
    public bool? HasDefaultRecord { get; init; }
}

public sealed record UnityMetadataMethod(string DeclaringType, string Name, int ParameterCount, bool IsStatic,
    ushort Flags, string? ReturnType = null)
{
    public IReadOnlyList<string> ParameterTypes { get; init; } = [];
    public int? DeclaringTypeDefinitionIndex { get; init; }
    public int? ReturnRuntimeTypeIndex { get; init; }
    public uint? MetadataToken { get; init; }
}

public sealed record UnityMetadataType(string Namespace, string Name, IReadOnlyList<UnityMetadataField> Fields)
{
    public string FullName => Namespace.Length == 0 ? Name : Namespace + "." + Name;
    public string? BaseType { get; init; }
    public string? DeclaringType { get; init; }
    public IReadOnlyList<string> Interfaces { get; init; } = [];
    public IReadOnlyList<UnityMetadataMethod> Methods { get; init; } = [];
    public int? TypeDefinitionIndex { get; init; }
    public int? ByValueRuntimeTypeIndex { get; init; }
    public int? BaseRuntimeTypeIndex { get; init; }
    public int? DeclaringRuntimeTypeIndex { get; init; }
    public int? DeclaringTypeDefinitionIndex { get; init; }
    public IReadOnlyList<int> InterfaceRuntimeTypeIndices { get; init; } = [];
}

public sealed class UnityMetadataSummary
{
    public UnityMetadataStatus Status { get; }
    public string Diagnostic { get; }
    public int? MetadataVersion { get; }
    public string? Layout { get; }
    public bool? IsEncrypted { get; }
    public int TypeCount { get; }
    public int FieldCount { get; }
    public int MethodCount { get; }
    public IReadOnlyList<UnityMetadataType> CandidateTypes { get; }
    private readonly IReadOnlyList<UnityMetadataType> searchableTypes;

    internal UnityMetadataSummary(UnityMetadataStatus status, string diagnostic, int? metadataVersion = null,
        string? layout = null, bool? isEncrypted = null, int typeCount = 0, int fieldCount = 0,
        List<UnityMetadataType>? types = null, List<UnityMetadataType>? searchableTypes = null, int methodCount = 0)
    {
        Status = status;
        Diagnostic = diagnostic;
        MetadataVersion = metadataVersion;
        Layout = layout;
        IsEncrypted = isEncrypted;
        TypeCount = typeCount;
        FieldCount = fieldCount;
        MethodCount = methodCount;
        CandidateTypes = types?.AsReadOnly() ?? (IReadOnlyList<UnityMetadataType>)[];
        this.searchableTypes = searchableTypes?.AsReadOnly() ?? CandidateTypes;
    }

    public IReadOnlyList<UnityMetadataType> FindCandidateTypes(Func<string, bool> fieldMatcher, int maxResults = 128)
    {
        ArgumentNullException.ThrowIfNull(fieldMatcher);
        ArgumentOutOfRangeException.ThrowIfNegative(maxResults);
        var matches = new List<UnityMetadataType>();
        foreach (var type in CandidateTypes)
        {
            if (matches.Count >= maxResults) break;
            if (type.Fields.Any(field => field.IsStatic != true && field.IsLiteral != true
                && field.IsReadOnly != true && fieldMatcher(field.Name)))
                matches.Add(type);
        }
        return matches.AsReadOnly();
    }

    public IReadOnlyList<UnityMetadataMethod> FindMethods(Func<string, bool> typePredicate,
        Func<string, bool> methodPredicate, int maxResults = 128)
    {
        ArgumentNullException.ThrowIfNull(typePredicate);
        ArgumentNullException.ThrowIfNull(methodPredicate);
        ArgumentOutOfRangeException.ThrowIfNegative(maxResults);
        return searchableTypes.Where(type => type.Methods.Count != 0 && typePredicate(type.FullName))
            .SelectMany(type => type.Methods).Where(method => methodPredicate(method.Name))
            .Take(maxResults).ToList().AsReadOnly();
    }
}

internal static class UnityStaticMetadata
{
    internal const int MaxTypeCount = 200_000;
    internal const int MaxFieldCount = 1_000_000;
    internal const int MaxNameLength = 1024;

    private static readonly string[] FrameworkNamespaces =
        ["System", "Microsoft", "Mono", "UnityEngine", "UnityEditor", "UnityEditorInternal", "Unity", "TMPro", "Il2CppSystem"];

    internal static bool IsFrameworkNamespace(string nameSpace) => FrameworkNamespaces.Any(prefix =>
        nameSpace.Equals(prefix, StringComparison.Ordinal) || nameSpace.StartsWith(prefix + ".", StringComparison.Ordinal));

    internal static bool IsGeneratedName(string name) =>
        name.StartsWith('<') || name == "UnitySourceGeneratedAssemblyMonoScriptTypes";

    internal static bool IsValidIdentifier(string name, bool allowEmpty = false) =>
        (allowEmpty || name.Length > 0) && name.Length <= MaxNameLength && !name.Any(char.IsControl);

    internal static string LocalFullPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            string root = Path.GetPathRoot(full)!;
            if (full.StartsWith(@"\\", StringComparison.Ordinal) || new DriveInfo(root).DriveType == DriveType.Network
                || full.AsSpan(root.Length).Contains(':'))
                throw new NotSupportedException("静态检查需要本地普通文件，不读取备用数据流。");
        }
        return full;
    }

    internal static bool IsExistingPlainFile(string path)
    {
        // Inspect a link itself before looking beneath it. A local-looking path can otherwise
        // traverse a directory junction or a symlink into a network or device path.
        string current = Path.GetPathRoot(path)!;
        var attributes = FileAttributes.Directory;
        try
        {
            foreach (string component in path[current.Length..].Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, component);
                attributes = File.GetAttributes(current);
                if ((attributes & FileAttributes.ReparsePoint) != 0)
                    throw new NotSupportedException("Unity 静态检查不跟随重解析点。");
            }
            return (attributes & FileAttributes.Directory) == 0;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
    }

    internal static (byte[]? Bytes, UnityMetadataStatus Status, string Diagnostic) ReadFile(string path, int maxBytes)
    {
        try
        {
            string full = LocalFullPath(path);
            if (!IsExistingPlainFile(full))
                return (null, UnityMetadataStatus.FileUnavailable, "没有对应的本地普通文件。");
            using var file = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read,
                bufferSize: 16 * 1024, FileOptions.SequentialScan);
            long length = file.Length;
            if (length > maxBytes)
                return (null, UnityMetadataStatus.SizeLimitExceeded, $"文件超出 {maxBytes / (1024 * 1024)} MiB 只读预算。");
            var data = new byte[(int)length];
            file.ReadExactly(data);
            if (file.Length != data.Length)
                return (null, UnityMetadataStatus.FileUnavailable, "读取期间文件大小已变化。");
            return (data, UnityMetadataStatus.Parsed, "");
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException or UnauthorizedAccessException or IOException)
        {
            return (null, UnityMetadataStatus.FileUnavailable, "无法读取指定的本地文件。");
        }
    }
}
