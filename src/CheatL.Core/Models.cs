using System.Globalization;

namespace CheatL.Core;

public enum NumberKind { Int32, Int64, Float32, Float64, Int16, UInt16, Byte }
public enum ScalarLockMode { Fixed = 0, AllowIncrease = 1, AllowDecrease = 2 }
public enum ScanCompareMode
{
    Exact = 0,
    Between = 1,
    Increased = 2,
    Decreased = 3,
    Changed = 4,
    Unchanged = 5,
    IncreasedBy = 6,
    DecreasedBy = 7,
    GreaterThan = 8,
    LessThan = 9
}

public enum FloatMatchMode { Exact = 0, Rounded = 1, Truncated = 2 }

public sealed record ManualAddressPreview(
    bool Valid,
    ulong ResolvedAddress,
    string CurrentValue,
    string Summary,
    string Error = "");
public static class Numbers
{
    internal const int PreferredObservationPriority = 45;
    internal static readonly NumberKind[] DefaultSearchKinds =
        [NumberKind.Int32, NumberKind.Int64, NumberKind.Float32, NumberKind.Float64];

    public static int Size(NumberKind kind) => kind switch
    {
        NumberKind.Byte => sizeof(byte),
        NumberKind.Int16 or NumberKind.UInt16 => sizeof(short),
        NumberKind.Int32 or NumberKind.Float32 => sizeof(int),
        NumberKind.Int64 or NumberKind.Float64 => sizeof(long),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static double Decode(ReadOnlySpan<byte> bytes, NumberKind kind) => kind switch
    {
        NumberKind.Byte => bytes[0],
        NumberKind.Int16 => BitConverter.ToInt16(bytes),
        NumberKind.UInt16 => BitConverter.ToUInt16(bytes),
        NumberKind.Int32 => BitConverter.ToInt32(bytes),
        NumberKind.Int64 => BitConverter.ToInt64(bytes),
        NumberKind.Float32 => BitConverter.ToSingle(bytes),
        NumberKind.Float64 => BitConverter.ToDouble(bytes),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static string Format(ReadOnlySpan<byte> bytes, NumberKind kind) => kind switch
    {
        NumberKind.Byte => bytes[0].ToString(CultureInfo.InvariantCulture),
        NumberKind.Int16 => BitConverter.ToInt16(bytes).ToString(CultureInfo.InvariantCulture),
        NumberKind.UInt16 => BitConverter.ToUInt16(bytes).ToString(CultureInfo.InvariantCulture),
        NumberKind.Int32 => BitConverter.ToInt32(bytes).ToString(CultureInfo.InvariantCulture),
        NumberKind.Int64 => BitConverter.ToInt64(bytes).ToString(CultureInfo.InvariantCulture),
        NumberKind.Float32 => BitConverter.ToSingle(bytes).ToString("G9", CultureInfo.InvariantCulture),
        NumberKind.Float64 => BitConverter.ToDouble(bytes).ToString("G17", CultureInfo.InvariantCulture),
        _ => throw new ArgumentOutOfRangeException(nameof(kind))
    };
    public static byte[] Encode(string value, NumberKind kind)
    {
        var culture = CultureInfo.InvariantCulture;
        switch (kind)
        {
            case NumberKind.Byte: return [byte.Parse(value, NumberStyles.Integer, culture)];
            case NumberKind.Int16: return BitConverter.GetBytes(short.Parse(value, NumberStyles.Integer, culture));
            case NumberKind.UInt16: return BitConverter.GetBytes(ushort.Parse(value, NumberStyles.Integer, culture));
            case NumberKind.Int32: return BitConverter.GetBytes(int.Parse(value, NumberStyles.Integer, culture));
            case NumberKind.Int64: return BitConverter.GetBytes(long.Parse(value, NumberStyles.Integer, culture));
            case NumberKind.Float32:
                var f = float.Parse(value, NumberStyles.Float, culture);
                if (!float.IsFinite(f)) throw new FormatException("不能写入 NaN 或无穷值。");
                return BitConverter.GetBytes(f);
            case NumberKind.Float64:
                var d = double.Parse(value, NumberStyles.Float, culture);
                if (!double.IsFinite(d)) throw new FormatException("不能写入 NaN 或无穷值。");
                return BitConverter.GetBytes(d);
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }
    public static bool Plausible(double value) => double.IsFinite(value) && Math.Abs(value) <= 1_000_000_000 && (value == 0 || Math.Abs(value) >= 0.00001);
    public static bool Same(double a, double b) => Math.Abs(a - b) <= Math.Max(0.000001, Math.Max(Math.Abs(a), Math.Abs(b)) * 0.000001);

    // A display/admission prior, not a statement that this address is health.
    // Compare decoded magnitudes: 10 stored as double must rank just like integer 10.
    public static int HealthPrior(double before, double current)
    {
        if (!double.IsFinite(before) || !double.IsFinite(current) || before < 0 || current < 0) return -100;
        if (current > 10000) return -60;
        double change = Math.Abs(current - before);
        int score = current is > 0 and <= 1000 ? 15 : current == 0 ? 5 : -10;
        if (Math.Abs(current-Math.Round(current)) <= 0.0001) score += 15;
        else if (before is > 0 and <= 1000 && current is > 0 and <= 1000
            && change >= 1 && change <= before * 0.5) score += 5;
        if (before is > 0 and <= 1000) score += 10;
        if (before is 5 or 10 or 20 or 50 or 60 or 80 or 100) score += 12;
        if (before > 0 && change <= Math.Max(5, before*0.5)) score += 15;
        if (before > 10000) score -= 80; // E.g. 65536 -> 0 is not evidence for a small health pool.
        else if (change > Math.Max(10, before*0.75)) score -= 15;
        return score;
    }

    internal static bool UnusualObservation(double before, double current, NumberKind kind)
    {
        double smaller = Math.Min(Math.Abs(before), Math.Abs(current));
        double larger = Math.Max(Math.Abs(before), Math.Abs(current));
        if (larger >= 100_000_000 && larger > Math.Max(1, smaller) * 1000) return true;
        return kind is NumberKind.Float32 or NumberKind.Float64 && larger > 0
            && (larger < 0.001 || smaller is > 0 and < 0.001 && larger > smaller * 1000);
    }

    internal static int ObservationPriority(double before, double current, NumberKind kind)
    {
        if (UnusualObservation(before, current, kind)) return -120;
        int score = HealthPrior(before, current);
        // A fractional resource or normalized gauge can change by less than one unit.
        if (kind is NumberKind.Float32 or NumberKind.Float64 && before is >= 0.001 and <= 1000
            && current is >= 0.001 and <= 1000 && before != current
            && (before != Math.Truncate(before) || current != Math.Truncate(current))
            && Math.Abs(current - before) <= Math.Max(1, before * 0.5))
            return Math.Max(score, PreferredObservationPriority);
        return score;
    }
}

public record Observation(double Time, string Text, double Number);
public record ValueChange(Observation Before, Observation After);
public sealed class History
{
    readonly Observation?[] samples = new Observation?[24];
    int next, count;
    public int Count => count;
    internal Observation? Latest => count == 0 ? null : samples[(next - 1 + samples.Length) % samples.Length];
    public void Add(Observation value) { samples[next] = value; next = (next + 1) % samples.Length; count = Math.Min(count + 1, samples.Length); }
    internal void Clear() { Array.Clear(samples); next = count = 0; }
    internal bool HasRecentAlternation(double now, double seconds)
    {
        string? newest = null, other = null, previous = null;
        int transitions = 0;
        for (int offset = 1; offset <= count; offset++)
        {
            var sample = samples[(next - offset + samples.Length) % samples.Length]!;
            if (now - sample.Time > seconds) break;
            if (sample.Text == previous) continue;
            previous = sample.Text;
            if (newest == null) newest = sample.Text;
            else if (other == null) other = sample.Text;
            else if (sample.Text != (transitions % 2 == 0 ? newest : other)) return false;
            if (++transitions == 4) return true;
        }
        return false;
    }
    internal bool HasSustainedChanges(double now, double seconds)
    {
        const double longestQuietGap = 1.2;
        Observation? newer = null;
        double newestChange = 0, latestBoundary = now;
        int changes = 0;
        for (int offset = 1; offset <= count; offset++)
        {
            var sample = samples[(next - offset + samples.Length) % samples.Length]!;
            if (now - sample.Time > seconds) break;
            if (newer != null && newer.Text != sample.Text)
            {
                // Repeated tracking and scan samples of the same value do not affect cadence.
                double boundary = newer.Time;
                if (latestBoundary - boundary > longestQuietGap) break;
                latestBoundary = boundary;
                if (++changes == 1) newestChange = boundary;
                if (changes >= 5 && newestChange - boundary >= 1) return true;
            }
            newer = sample;
        }
        return false;
    }
    public Observation? At(double now, double seconds)
    {
        var target = now - seconds;
        // Pick a real sample at or before the requested point; never interpolate or invent history.
        return All().Where(x => x.Time <= target && target - x.Time <= 0.8).OrderByDescending(x => x.Time).FirstOrDefault();
    }
    public IEnumerable<Observation> All()
    {
        for (int i = 0; i < count; i++) yield return samples[(next - count + samples.Length + i) % samples.Length]!;
    }
    internal int RecentChanges(double now, double seconds)
    {
        if (count < 2) return 0;
        int first = (next - count + samples.Length) % samples.Length;
        var previous = samples[first]!;
        int changes = 0;
        for (int offset = 1; offset < count; offset++)
        {
            var current = samples[(first + offset) % samples.Length]!;
            if (now - current.Time <= seconds && previous.Text != current.Text) changes++;
            previous = current;
        }
        return changes;
    }
}

public sealed class Candidate
{
    public required string Id { get; init; }
    public required ulong Address { get; init; }
    public required NumberKind Kind { get; init; }
    public string Name { get; set; } = "待辨认数值";
    public string Evidence { get; set; } = "仅发现变化，尚无属性语义证据";
    public History History { get; } = new();
    public ValueChange? LastChange { get; set; }
    internal ValueChange? PairedObservedChange { get; set; }
    internal bool PairedObservationRounded { get; set; }
    internal ObservedPercentEvidence? PercentObservedChange { get; set; }
    internal ValueChange? DirectionObservedChange { get; set; }
    public double LastMarkedChange { get; set; } = -1;
    public int RecentChanges(double now) => History.RecentChanges(now, 5);
    public byte[] LastBytes { get; set; } = [];
    public double LastRead { get; set; }
    internal double LastExactTrackAttempt { get; set; }
    public int Changes { get; set; }
    public int EventMatches { get; set; }
    public bool Confirmed { get; set; }
    internal bool RequiresReconfirmation { get; set; }
    internal long ReadGeneration { get; set; }
    internal string? ObservedBinding { get; set; }
    internal string? ObservedGroupId { get; set; }
    internal int? ObservedShapeRank { get; set; }
    public bool TrialWritten { get; set; }
    public bool Verified { get; set; }
    public bool AdaptivePromoted { get; set; }
    public double EditScale { get; set; } = 1.0;
    public ulong[]? MirrorAddresses { get; set; }
    public DynamicAddressResolver? DynamicResolver { get; set; }
    internal bool QuickPinBound { get; set; }
    internal bool DynamicUnavailable { get; set; }
    public byte[]? LockedBytes { get; set; }
    public ScalarLockMode LockMode { get; set; } = ScalarLockMode.Fixed;
    public bool Invalid { get; set; }
    public int NumericPriority { get; set; }
    public bool Preferred => Confirmed || EventMatches > 0 || (!Invalid && NumericPriority >= Numbers.PreferredObservationPriority);
    internal int NumericShapeScore => NumericPriority - Math.Min(Changes, 100);
    public int Score => EventMatches * 200 + (Confirmed ? 10000 : 0) + NumericShapeScore;
}

public enum ExactQueryKind { None, Numeric, UnknownInitial, Aob, Utf8String, Utf16String }

public sealed record DirectWriteResult(string PriorValue, string TargetValue, string ReadbackValue, bool ReadbackMatched);

public record CandidateView(string Id, string Name, string ThreeSeconds, string OneSecond, string Current,
    string State, string Evidence, string Storage, int Score, string LastChange = "— 尚无变化",
    IReadOnlyList<CandidateType>? Types = null)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public int HudPriority { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? HudToken { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string DisplayName => HudToken == null ? Name : $"{Name} · 画面同值 {HudToken}";
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresReconfirmation { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStarred { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string StarGlyph => IsStarred ? "★" : "☆";
    [System.Text.Json.Serialization.JsonIgnore]
    public ulong Address { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string Location { get; init; } = "";
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsStaticAddress { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public bool ValueJustChanged { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string PreviousValue { get; init; } = "—";
    [System.Text.Json.Serialization.JsonIgnore]
    public string FirstValue { get; init; } = "—";
}
public record CandidateType(string Id, string Label);
public sealed record ConfirmedNumber(string Id, string Name, NumberKind Kind, string Value, string Evidence,
    bool CanApply, bool CanConfirmEffect, bool CanLock, string? LockedValue)
{
    public string? StorageBinding { get; init; }
    public bool AdaptivePromoted { get; init; }
    public double EditScale { get; init; } = 1.0;
}
public record ScanStats(string Status, long SnapshotBytes, long ReadBytes, long Failures, int Candidates, int Locks, long WindowOffset)
{
    public bool Searching { get; init; }
}

public record ScanOptions(int SnapshotMiB = 16, int ReadMiBPerSecond = 8, int MaxCandidates = 2048, int MaxTracked = 128, int WindowSeconds = 6)
{
    /// <summary>
    /// When true (or null with NativeMemorySource), user-initiated exact/refine scans run multi-threaded
    /// SIMD chunk scans at full native throughput without the background 8 MiB/s observation throttle.
    /// </summary>
    public bool? FastExactScan { get; init; }

    public void Validate()
    {
        if (SnapshotMiB is < 1 or > 64 || ReadMiBPerSecond is < 1 or > 32 || MaxCandidates is < 1 or > 65536 || MaxTracked is < 1 or > 4096 || WindowSeconds is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(ScanOptions));
    }
}
