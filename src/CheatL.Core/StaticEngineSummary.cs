using System.Text.Json;
using System.Text.Json.Serialization;

namespace CheatL.Core;

public enum StaticEngineKind { Unknown, Ambiguous, UnityMono, UnityIl2Cpp, Unreal, Godot4DotNet, DotNetCoreClr, DotNetFramework }

// Only verified categorical and numeric facts cross the helper boundary.
public sealed record StaticEngineSummary(
    [property: JsonRequired] int Schema,
    [property: JsonRequired] StaticEngineKind Kind,
    int? MetadataVersion = null, int? TypeCount = null, int? CandidateCount = null,
    int? Major = null, int? Minor = null, int? Patch = null,
    bool UsesIoStore = false, bool VersionConflict = false);

public static class StaticEngineProtocol
{
    public const string Command = "--inspect-static-installation";
    public const int Schema = 1;
    public const int MaxPathCharacters = 4096;
    public const int MaxReplyCharacters = 2048;
    public const int CandidateLimit = 32;

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter<StaticEngineKind>(JsonNamingPolicy.CamelCase, allowIntegerValues: false) }
    };

    public static bool IsExecutablePath(string? path)
    {
        if (path is not { Length: > 0 and <= MaxPathCharacters } || path.Any(char.IsControl)
            || !Path.IsPathFullyQualified(path) || !Path.GetExtension(path).Equals(".exe", StringComparison.OrdinalIgnoreCase))
            return false;
        if (!OperatingSystem.IsWindows()) return true;
        if (path[0] is '\\' or '/') return false;
        return !path.AsSpan(Path.GetPathRoot(path)!.Length).Contains(':');
    }

    public static string Encode(StaticEngineSummary value) =>
        IsValid(value) ? JsonSerializer.Serialize(value, Json)
            : throw new InvalidDataException("静态引擎摘要超出协议范围。");

    public static StaticEngineSummary? Decode(string reply)
    {
        if (reply.Length is 0 or > MaxReplyCharacters) return null;
        try
        {
            var value = JsonSerializer.Deserialize<StaticEngineSummary>(reply, Json);
            return value != null && IsValid(value) ? value : null;
        }
        catch (JsonException) { return null; }
    }

    static bool IsValid(StaticEngineSummary value)
    {
        if (value.Schema != Schema) return false;
        bool noMetadata = value.MetadataVersion == null && value.TypeCount == null && value.CandidateCount == null;
        bool noUnreal = value.Major == null && value.Minor == null && value.Patch == null
            && !value.UsesIoStore && !value.VersionConflict;
        bool countsKnown = value.TypeCount is >= 0 and <= 200_000
            && value.CandidateCount is >= 0 and <= CandidateLimit;
        return value.Kind switch
        {
            StaticEngineKind.Unknown or StaticEngineKind.Ambiguous => noMetadata && noUnreal,
            StaticEngineKind.UnityMono => noUnreal && (noMetadata || countsKnown && value.MetadataVersion == null),
            StaticEngineKind.UnityIl2Cpp => noUnreal && (noMetadata || countsKnown && value.MetadataVersion is 24 or 27 or 29 or 31),
            StaticEngineKind.Unreal => noMetadata && (
                value.Major == null && value.Minor == null && value.Patch == null
                || !value.VersionConflict && value.Major is 4 or 5 && value.Minor is >= 0 and <= 99
                    && value.Patch is null or >= 0 and <= 999),
            StaticEngineKind.Godot4DotNet => noMetadata && !value.UsesIoStore && !value.VersionConflict && (
                value.Major == null && value.Minor == null && value.Patch == null
                || value.Major == 4 && value.Minor is >= 0 and <= 99 && value.Patch is null or >= 0 and <= 999),
            StaticEngineKind.DotNetCoreClr or StaticEngineKind.DotNetFramework => noMetadata && noUnreal,
            _ => false
        };
    }
}
