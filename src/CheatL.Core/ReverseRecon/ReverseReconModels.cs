// SPDX-License-Identifier: GPL-3.0-or-later
namespace CheatL.Core.ReverseRecon;

public enum ProtectionSeverity
{
    None,
    Advisory,
    StrongBarrier
}

public sealed record ProtectionFinding(
    string Category,
    string Product,
    ProtectionSeverity Severity,
    string Evidence,
    string ImpactOnTtc);

public sealed record NumericEncodingHint(
    string SuggestedType,
    string Reason,
    double? ScaleFactor = null);

public sealed record GameCapabilityReport(
    string GameRootAlias,
    string ExecutableName,
    string Arch,
    string EngineFamily,
    string SubEngineOrVersion,
    IReadOnlyList<string> EmbeddedScriptVms,
    IReadOnlyList<ProtectionFinding> Protections,
    IReadOnlyList<NumericEncodingHint> NumericHints,
    IReadOnlyList<string> AvailablePackProviders,
    IReadOnlyList<string> DetectedDataTableFormats,
    IReadOnlyList<string> DetectedSaveFormats,
    IReadOnlyList<string> RecommendedRoutes,
    IReadOnlyList<string> CapabilityLimitations,
    long ElapsedMs);

public sealed record BinarySectionSummary(
    string Name,
    uint VirtualAddress,
    uint VirtualSize,
    uint RawSize,
    bool IsExecutable,
    bool IsWritable,
    double ShannonEntropy);

public sealed record BinaryStructureSummary(
    string ModuleName,
    string Arch,
    ulong ImageBase,
    string CompilerHint,
    string? PdbFileName,
    IReadOnlyList<BinarySectionSummary> Sections,
    IReadOnlyList<string> GraphicsImports,
    IReadOnlyList<string> ScriptVmImports,
    IReadOnlyList<string> AntiCheatImports,
    IReadOnlyList<string> CompressionImports,
    IReadOnlyList<string> EmbeddedVmMarkers,
    IReadOnlyList<string> MsvcRttiClasses,
    IReadOnlyList<string> ItaniumRttiClasses,
    IReadOnlyList<string> ExportedSymbols,
    IReadOnlyList<ProtectionFinding> BinaryProtections,
    string? LimitationNote = null);

public sealed record StringXrefHit(
    string MatchedString,
    ulong StringVa,
    ulong CodeVa,
    ulong CodeRva,
    string LocationLabel,
    IReadOnlyList<string> DisassemblyLines,
    ulong? FunctionStartRva = null,
    ulong? FunctionEndRva = null,
    IReadOnlyList<ulong>? CallerRvas = null);

public sealed record StringXrefResult(
    string ModuleName,
    string Query,
    int MatchedStringCount,
    IReadOnlyList<StringXrefHit> Hits,
    bool Truncated,
    long ElapsedMs,
    string? Note = null);

public sealed record StaticSymbolMatch(
    string Name,
    string Kind,
    string OwnerOrScope,
    string Source,
    string Detail = "");

public sealed record StaticSymbolSearchResult(
    string Query,
    string Scope,
    int TotalScannedSources,
    IReadOnlyList<StaticSymbolMatch> Matches,
    bool Truncated,
    string? Note = null);

public sealed record PackEntrySummary(
    string PackRelativePath,
    string EntryPath,
    long UncompressedBytes,
    string Format,
    string ProviderId);

public sealed record PackEntryListing(
    string GameRootAlias,
    string Query,
    IReadOnlyList<string> ActiveProviders,
    int TotalMatched,
    IReadOnlyList<PackEntrySummary> Entries,
    bool Truncated,
    string? Note = null);

public sealed record PackEntrySlice(
    string PackRelativePath,
    string EntryPath,
    int OffsetBytes,
    int ReturnedBytes,
    bool EndOfEntry,
    string Content,
    string? Note = null);

public sealed record SaveChecksumDiagnostic(
    bool HasDetectedChecksum,
    string Algorithm,
    int? OffsetBytes,
    string Summary);

public sealed record ManagedDecompileResult(
    bool Ok,
    string AssemblyRelativePath,
    string ResolvedTypeName,
    string? ResolvedMethodName,
    IReadOnlyList<string> AvailableMethods,
    string SourceCode,
    int TotalLines,
    bool Truncated,
    long ElapsedMs,
    bool IsIl2CppNativeAot = false,
    string? Note = null);

public sealed record WildcardAobResult(
    bool Ok,
    string ModuleName,
    ulong TargetRva,
    string Pattern,
    int PatternBytes,
    int MatchCount,
    bool IsUnique,
    ulong? FunctionStartRva,
    ulong? FunctionEndRva,
    IReadOnlyList<string> DisassemblyLines,
    string? Note = null);

public sealed record GameDictionaryEntry(
    string Category,
    string KeyOrId,
    string DisplayName,
    string SampleValue,
    string Source);

public sealed record GameDictionaryLookupResult(
    string Query,
    string Category,
    int TotalMatched,
    IReadOnlyList<GameDictionaryEntry> Entries,
    bool Truncated,
    string? Note = null);

public sealed record StaticAnchorCandidate(
    string Strategy,
    string ModuleName,
    ulong Rva,
    ulong? FunctionStartRva,
    ulong? FunctionEndRva,
    string? FreshWildcardAob,
    bool AobIsUnique,
    string Evidence);

public sealed record StaticAnchorRelocationResult(
    bool Ok,
    string StrategyUsed,
    string ModuleName,
    int CandidateCount,
    IReadOnlyList<StaticAnchorCandidate> Candidates,
    long ElapsedMs,
    string? Note = null);

/// <summary>
/// Unified strictly read-only, zero-execution static reverse-engineering and archive reconnaissance facade.
/// Consumed by both TTC's capability-boundary route advisor and Page 4 External AI ReadOnly tool contracts.
/// </summary>
public interface IStaticReverseInspector
{
    Task<GameCapabilityReport> InspectCapabilitiesAsync(
        string executablePath,
        IReadOnlyList<ModuleInfo>? loadedModules = null,
        CancellationToken ct = default);

    Task<PackEntryListing> ListPackEntriesAsync(
        string executablePath,
        string? query = null,
        string? extensionFilter = null,
        int maxResults = 40,
        CancellationToken ct = default);

    Task<PackEntrySlice> ReadPackEntrySliceAsync(
        string executablePath,
        string packRelativePath,
        string entryPath,
        int offsetBytes = 0,
        int maxBytes = 4096,
        CancellationToken ct = default);

    Task<StaticSymbolSearchResult> SearchSymbolsAsync(
        string executablePath,
        string query,
        string scope = "all",
        int maxResults = 30,
        CancellationToken ct = default);

    Task<BinaryStructureSummary> InspectBinaryStructureAsync(
        string executablePath,
        string? moduleFileName = null,
        CancellationToken ct = default);

    Task<StringXrefResult> FindStringCodeXrefsAsync(
        string executablePath,
        string stringQuery,
        string? moduleFileName = null,
        int maxHits = 5,
        CancellationToken ct = default);

    Task<ManagedDecompileResult> DecompileManagedMethodAsync(
        string executablePath,
        string typeName,
        string? methodName = null,
        string? assemblyFileName = null,
        int maxChars = 8192,
        CancellationToken ct = default);

    Task<WildcardAobResult> GenerateWildcardAobAsync(
        string executablePath,
        ulong targetRva,
        string? moduleFileName = null,
        int minBytes = 12,
        int maxBytes = 32,
        CancellationToken ct = default);

    Task<GameDictionaryLookupResult> LookupGameDictionaryAsync(
        string executablePath,
        string? query = null,
        string? category = null,
        int maxResults = 40,
        CancellationToken ct = default);

    Task<StaticAnchorRelocationResult> RelocateStaticAnchorAsync(
        string executablePath,
        string? moduleFileName = null,
        string? oldAobPattern = null,
        string? anchorString = null,
        string? managedType = null,
        string? managedMethod = null,
        int maxCandidates = 5,
        CancellationToken ct = default);
}
