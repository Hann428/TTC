namespace CheatL.Core.ThirdParty;

public enum ThirdPartyEntryKind
{
    PointerValue = 0,
    AobBytePatch = 1,
    AutoAssemblerScript = 2,
    ReadOnlyReference = 3,
    CaveInputValue = 4
}

public sealed record ThirdPartyAobVariant(
    string AobTemplate,
    string OriginalTemplate,
    string PatchTemplate,
    int PatchOffsetInAob,
    bool IsCodeCave,
    int SubGroup = 0,
    int CaptureByteWidth = 1,
    string? AnchorCaveName = null,
    int AnchorWindowBytes = 0,
    IReadOnlyList<ulong>? PlaceholderPageBases = null);

public sealed record FlingCaveHelperPayload(
    int CaveOffset,
    byte[] Bytes);

public sealed record FlingCaveNodeSpec(
    string CaveName,
    string? RelocationParentCaveName,
    IReadOnlyList<ThirdPartyAobVariant> Variants,
    IReadOnlyList<FlingCaveHelperPayload>? Helpers = null,
    bool IsOptionalSibling = false);

public sealed record FlingCaveChainSpec(
    string FamilyRootName,
    IReadOnlyList<FlingCaveNodeSpec> Nodes,
    string OwnerCaveName,
    int SlotOffset,
    NumberKind ValueKind);

public sealed record FlingCaveInputSpec(
    IReadOnlyList<FlingCaveChainSpec> FallbackChains,
    NumberKind ValueKind,
    string DefaultValue);

public sealed record ThirdPartyTrainerEntry(
    string Id,
    string Name,
    string Group,
    ThirdPartyEntryKind Kind,
    string SourceFile,
    string SourceFormat,
    string ModuleName = "",
    ulong StaticOffset = 0,
    long[]? PointerOffsets = null,
    NumberKind ValueKind = NumberKind.Int32,
    string DefaultValue = "",
    string AobPattern = "",
    int PatchOffset = 0,
    byte[]? PatchBytes = null,
    byte[]? ExpectedOriginalBytes = null,
    string AssemblerScript = "",
    bool CanExecute = false,
    string StatusNote = "",
    IReadOnlyList<ThirdPartyAobVariant>? Variants = null,
    FlingCaveInputSpec? CaveInput = null)
{
    public string SourceBadge => SourceFormat.Length > 0 ? $"[{SourceFormat}]" : "[三方]";
}

public sealed record ThirdPartyImportReport(
    string SourcePath,
    string DetectedFormat,
    bool IsPackedOrProtected,
    string ProtectionReason,
    IReadOnlyList<ThirdPartyTrainerEntry> Entries,
    string Summary);

public sealed record AobMatchResult(
    ulong Address,
    string ModuleName,
    ulong Rva,
    string Disassembly);

public sealed record ThirdPartyApplyResult(
    bool Success,
    bool Active,
    string Message,
    ulong TargetAddress = 0,
    ulong CaveAddress = 0,
    string Disassembly = "");
