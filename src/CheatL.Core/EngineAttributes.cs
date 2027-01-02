using System.Text.Json.Serialization;

namespace CheatL.Core;

public enum AttributeActionPolicy { ReadOnly, ApplyOnly, ApplyAndLock, LockOnly }
public enum AttributeControlMode { ReadOnly, NumericApplyAndLock, NumericLockOnly, NumericApplyOnly, SingleSwitch, BooleanApplyAndLock }

public sealed record EngineQuantitySample(double Amount, double Capacity);

public sealed record AttributeStructure(string OwnerClassToken = "", string Topology = "",
    string StorageKind = "", bool SupersededByPair = false, bool HasPairedSibling = false);

// No absolute addresses cross this protocol. The helper resolves names on every action.
public sealed record EngineAttribute(string Name, string Value, string Type,
    string Label = "", string Note = "含义待确认", bool CanTrialWrite = false, string SourceName = "", string Group = "",
    string ReferenceObjectId = "", double EditScale = 1, string EditUnit = "", string EditScope = "",
    AttributeMeaning? Meaning = null, string ObservedTotalValue = "", int EvidenceRank = 0, string WriteUnavailableReason = "",
    bool CanConfirmEffect = false, bool? CanLock = null)
{
    // Opaque identity of the displayed storage. This is separate from the value and write authorization.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageBinding { get; init; }

    // An explicit fixed-target lock can take its before-value from the live field at write time.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LiveLockTarget { get; init; }

    // Adapter declares field is calculated/clamped/reverted by game rules and should lock rather than single-apply.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RevertProne { get; init; }

    // Runtime snapback tracker confirmed a recent write snapped back after readback.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ObservedSnapback { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionPolicyReason { get; init; }

    // The adapter confirmed a live reading suitable for Quick, independently of write support.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ShowInQuickPanel { get; init; }

    // Opaque object identity for opening a linked reading's source view.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SourceObjectId { get; init; }

    // A companion reading from the same owner. It does not grant editing capability.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineQuantitySample? RelatedQuantity { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AttributeStructure? Structure { get; init; }
}
// Cached values help choose which object to inspect. Only Fields describes resolved storage.
public sealed record EngineCandidateField(string Name, string Type, string Value);
public sealed record EngineFieldNameHint(string Name, string Label, string Reason);
public sealed record EnginePlayer(string Identity, int Slot, IReadOnlyList<EngineAttribute> Fields,
    string DisplayName = "", string Evidence = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EngineCandidateField>? CandidatePreview = null);
// Discovery work only, never a confidence score or write authorization.
public sealed record EngineDiscoveryProgress(long VisitedSlots, long TotalSlots, int CompletedSweeps, int CollectedObjects, bool Targeted = false);
public sealed record EngineSnapshot(int ProcessId, long StartTicks, string Status, string Engine,
    string Rule, IReadOnlyList<EnginePlayer> Players, long ReadBytes, double ElapsedMs, bool Complete,
    EngineWriteResult? WriteResult = null, EngineLockStatus? LockStatus = null,
    IReadOnlyList<EngineWriteObservation>? WriteObservations = null, WavePresetStatus? WavePreset = null,
    bool WatchOnly = false, bool GenericReadOnly = false, bool SingleTrialAvailable = false, bool ExperimentalLockAvailable = false,
    bool ReadRetryAvailable = false, bool LockRecoveryAvailable = false, string ApplicationStatus = "",
    OwnedInventory? Inventory = null, ItemQuantityResult? ItemResult = null, EngineDiscoveryProgress? Discovery = null,
    FieldObservationStatus? FieldObservation = null, TrainerGameplay GameplayHint = TrainerGameplay.General,
    bool ApplicationRecoveryAvailable = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineObservationBatchResult? ObservationBatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool SupportsObservationBatch = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EngineFieldNameHint>? FieldNameHints = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LockPulseOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineCodePatchStatus? CodePatchStatus = null);
public sealed record EngineRequest(int ProcessId, bool Rediscover = false, EngineWriteRequest? Write = null,
    EngineLockRequest? Lock = null, WavePresetRequest? WavePreset = null, bool WatchOnly = false,
    string ObjectIdentity = "", string ObjectFilter = "", bool ReadInventory = false, ItemQuantityRequest? ChangeItemQuantity = null,
    FieldObservationRequest? FieldObservation = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineObservationBatchRequest? ObservationBatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool LockPulseOnly = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineCodePatchRequest? CodePatch = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool IncrementalDiscovery = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineGuidedDiscoveryHints? GuidedHints = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TargetValueHint = null);
public sealed record EngineCodePatchRequest(
    string Action,
    ulong TargetAddress = 0,
    int ValueSize = 4,
    string FieldLabel = "",
    string OriginalHex = "",
    string Identity = "",
    string FieldName = "",
    string StorageBinding = "",
    string FixedValue = "",
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<ulong>? AlliedAddresses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int Multiplier = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ProtectAllies = false);
public sealed record EngineCapturedWriterInfo(
    string ModuleName,
    ulong Rva,
    ulong InstructionAddress,
    string OriginalHex,
    string Kind,
    string Summary,
    bool CanSafeNop,
    bool CanNonDecreasingDetour,
    long HitCount,
    bool CanFixedValueDetour = false,
    bool IsFloatStore = false);
public sealed record EngineActiveCodePatchInfo(
    ulong InstructionAddress,
    string Mode,
    string ModuleName,
    ulong Rva,
    string Summary,
    string OriginalHex);
public sealed record EngineCodePatchStatus(
    bool Success,
    string Message,
    bool Observing = false,
    ulong ObservedDataAddress = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EngineCapturedWriterInfo? CapturedWriter = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<EngineActiveCodePatchInfo>? ActivePatches = null);
public sealed record FieldObservationRequest(string Identity, string Action, string Event);
public sealed record FieldObservationStatus(string Identity, string Message, bool Armed = false);
public sealed record EngineObservationBatchRequest(string Id, IReadOnlyList<ulong> ObjectIds, long StartTicks)
{
    public const int MaximumObjects = 8;
    public const int MaximumFieldsPerObject = 128;
}
public sealed record EngineObservationBatchResult(string Id, DateTimeOffset StartedAt, DateTimeOffset CompletedAt,
    IReadOnlyList<EngineObservationBatchSample> Samples);
public sealed record EngineObservationBatchSample(ulong ObjectId, string ScriptIdentity,
    IReadOnlyList<EngineObservationBatchField> Fields, bool ReadSucceeded = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool NumericCoverageLimited = false);
// Binding is an opaque session token. It changes when the underlying storage changes.
public sealed record EngineObservationBatchField(string Name, string Storage, string Binding, string Value);
public sealed record WavePresetRequest(string Action, long StartTicks, string Identity = "", long BaselineWave = -1, double TargetSeconds = 0);
public sealed record WavePresetStatus(bool Available, bool Armed, string Message, long BaselineWave = -1,
    double TargetSeconds = 0, bool Attempted = false, bool Applied = false,
    string CounterField = "", string TimerField = "");
public static class LockModes
{
    public const string Exact = "exact";
    public const string NonDecreasing = "non_decreasing";
    public const string ZeroClamp = "zero_clamp";
    public const string GainMultiplier = "gain_mult";

    public static string Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        NonDecreasing or "nondec" or "non-decreasing" or "floor" => NonDecreasing,
        ZeroClamp or "zero" or "zero-clamp" => ZeroClamp,
        GainMultiplier or "gain-mult" or "multiplier" or "mult" => GainMultiplier,
        _ => Exact
    };

    public static double ClampMultiplier(double multiplier)
        => double.IsFinite(multiplier) && multiplier > 1.0 ? Math.Clamp(multiplier, 1.5, 1000.0) : 2.0;
}

public sealed record EngineLockRequest(string Action, EngineWriteRequest? Target = null, string Identity = "", string Field = "")
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double GainMultiplier { get; init; }
}
public sealed record EngineLockEntry(string Identity, string Field, string Value, bool Active, string Message, bool Waiting = false,
    bool Verifying = false, bool RecoverOnReadFailure = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Prepared { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageBinding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double GainMultiplier { get; init; }
}
public sealed record EngineLockStatus(bool Active, string Message, string Field = "", string Value = "",
    IReadOnlyList<EngineLockEntry>? Entries = null);
public sealed record EngineWriteRequest(long StartTicks, string Identity, string Field, string Type,
    string ExpectedValue, string NewValue, bool GamePaused, bool UserInitiated = false, bool PreparingLock = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StorageBinding { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LockMode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public double GainMultiplier { get; init; }
    // Local presentation evidence, excluded from the raw-value protocol.
    [JsonIgnore] public double? DisplayScale { get; init; }
    [JsonIgnore] public string? DisplayUnit { get; init; }
    public bool MatchesField(EngineAttribute? field)
    {
        if (field == null || field.Name != Field || field.StorageBinding != StorageBinding) return false;
        bool typeMatches = field.Type == Type
            || (Field.StartsWith("v8.", StringComparison.Ordinal)
                && Type is ("Int32" or "Float64")
                && field.Type is ("Int32" or "Float64"));
        return typeMatches && (DisplayScale == null || DisplayScale == field.EditScale && DisplayUnit == field.EditUnit);
    }
}
public sealed record EngineWriteResult(bool Attempted, bool ReadBackMatches, string Message, bool BattleReadbackChanged = false, bool BattlePrewriteChanged = false, bool BattleValueChanged = false,
    string? ObservedValue = null, bool TransientConflict = false);

// Produced by an adapter at the write boundary, including periodic lock writes.
public sealed record EngineWriteObservation(DateTimeOffset AtUtc, string Identity, string Field, string Type,
    string Before, string Target, EngineWriteResult Result)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public EngineQuantitySample? RelatedQuantityReadBack { get; init; }

    // A guarded observation after the immediate write readback, reported when the two values differ.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ObservedSubsequentValue { get; init; }
}

// Presentation/session grouping only. The helper still verifies actual ownership before writing.
public static class EngineIdentity
{
    public static string Player(string identity)
    {
        int battle = identity.IndexOf(":battle:", StringComparison.Ordinal);
        return battle < 0 ? identity : identity[..battle];
    }
}

public sealed class AttributeHistory
{
    readonly Queue<(DateTimeOffset Time, string Health, string Money)> samples = new();
    public string Identity { get; private set; } = "";
    public void Clear() { samples.Clear(); Identity = ""; }
    public void Add(string identity, DateTimeOffset time, string health, string money)
    {
        if (identity != Identity) { samples.Clear(); Identity = identity; }
        samples.Enqueue((time, health, money));
        while (samples.Count > 24) samples.Dequeue();
    }
    public (string Health, string Money) At(DateTimeOffset now, double seconds)
    {
        var found = samples.LastOrDefault(x => x.Time <= now.AddSeconds(-seconds));
        return found.Time == default || now - found.Time > TimeSpan.FromSeconds(seconds + 1.5)
            ? ("—", "—") : (found.Health, found.Money);
    }
}
