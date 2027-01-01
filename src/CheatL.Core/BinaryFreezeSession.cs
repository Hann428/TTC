using System.Globalization;

namespace CheatL.Core;

public enum BisectHalf
{
    None = 0,
    First = 1,
    Second = 2
}

public sealed record ProbeWriteOutcome(
    string CandidateId,
    string OriginalValue,
    string TargetValue,
    string ReadbackValue,
    bool StorageAccepted,
    string Summary);

/// <summary>
/// Cross-game binary-search freeze helper: narrows 2..64 scan candidates to a single true address
/// in ceil(log2(N)) explicit user-confirmed steps, with full undo and guaranteed unfreeze discipline.
/// </summary>
public sealed class BinaryFreezeSession
{
    public const int MaxBatchSize = 64;

    readonly List<string> allCandidates;
    readonly Stack<(int Start, int Count)> history = new();

    public BinaryFreezeSession(IReadOnlyList<string> candidateIds)
    {
        ArgumentNullException.ThrowIfNull(candidateIds);
        var unique = new List<string>(Math.Min(candidateIds.Count, MaxBatchSize));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string id in candidateIds)
        {
            if (string.IsNullOrWhiteSpace(id) || !seen.Add(id)) continue;
            unique.Add(id);
            if (unique.Count >= MaxBatchSize) break;
        }
        if (unique.Count < 2)
            throw new ArgumentException("二分试冻至少需要 2 条不同候选。", nameof(candidateIds));

        allCandidates = unique;
        history.Push((0, allCandidates.Count));
        FrozenHalf = BisectHalf.None;
    }

    public int TotalCount => allCandidates.Count;
    public int ActiveStart => history.Peek().Start;
    public int ActiveCount => history.Peek().Count;
    public int StepCount => Math.Max(0, history.Count - 1);
    public int EstimatedStepsRemaining => ActiveCount <= 1 ? 0 : (int)Math.Ceiling(Math.Log2(ActiveCount));
    public BisectHalf FrozenHalf { get; private set; }
    public bool IsResolved => ActiveCount == 1;
    public string? ResolvedCandidateId => IsResolved ? allCandidates[ActiveStart] : null;
    public bool CanUndo => history.Count > 1;

    public IReadOnlyList<string> ActiveIds => Slice(ActiveStart, ActiveCount);

    public IReadOnlyList<string> FirstHalfIds
    {
        get
        {
            if (ActiveCount <= 1) return ActiveIds;
            int firstCount = ActiveCount / 2;
            return Slice(ActiveStart, firstCount);
        }
    }

    public IReadOnlyList<string> SecondHalfIds
    {
        get
        {
            if (ActiveCount <= 1) return Array.Empty<string>();
            int firstCount = ActiveCount / 2;
            return Slice(ActiveStart + firstCount, ActiveCount - firstCount);
        }
    }

    public IReadOnlyList<string> CurrentlyFrozenIds => FrozenHalf switch
    {
        BisectHalf.First => FirstHalfIds,
        BisectHalf.Second => SecondHalfIds,
        _ => Array.Empty<string>()
    };

    public IReadOnlyList<string> SelectFreezeHalf(BisectHalf half)
    {
        if (half == BisectHalf.None)
        {
            FrozenHalf = BisectHalf.None;
            return Array.Empty<string>();
        }
        if (IsResolved)
        {
            FrozenHalf = BisectHalf.None;
            return Array.Empty<string>();
        }
        FrozenHalf = half;
        return CurrentlyFrozenIds;
    }

    public IReadOnlyList<string> MarkEffectObserved(bool effectInFrozenHalf)
    {
        if (IsResolved)
            return ActiveIds;
        if (FrozenHalf == BisectHalf.None)
            throw new InvalidOperationException("请先点击冻结前半区或后半区，再选择游戏里是否有反应。");

        int firstCount = ActiveCount / 2;
        int secondStart = ActiveStart + firstCount;
        int secondCount = ActiveCount - firstCount;

        bool keepFirst = (FrozenHalf == BisectHalf.First && effectInFrozenHalf)
            || (FrozenHalf == BisectHalf.Second && !effectInFrozenHalf);

        history.Push(keepFirst ? (ActiveStart, firstCount) : (secondStart, secondCount));
        FrozenHalf = BisectHalf.None;
        return ActiveIds;
    }

    public IReadOnlyList<string> Undo()
    {
        if (history.Count > 1)
            history.Pop();
        FrozenHalf = BisectHalf.None;
        return ActiveIds;
    }

    IReadOnlyList<string> Slice(int start, int count)
    {
        if (count <= 0) return Array.Empty<string>();
        var list = new List<string>(count);
        for (int i = 0; i < count; i++)
            list.Add(allCandidates[start + i]);
        return list;
    }
}

/// <summary>
/// Computes a minimal, safe, reversible probe write value (+1 / -1 at max / toggle bool)
/// so users can verify write acceptance and ownership on a harmless field before editing real targets.
/// </summary>
public static class ProbeWritePlanner
{
    public static bool TryComputeProbeValue(NumberKind kind, string currentValue, out string probeValue)
    {
        probeValue = "";
        if (string.IsNullOrWhiteSpace(currentValue)) return false;
        string trimmed = currentValue.Trim();

        switch (kind)
        {
            case NumberKind.Byte:
                if (!byte.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out byte u8)) return false;
                probeValue = (u8 == byte.MaxValue ? u8 - 1 : u8 + 1).ToString(CultureInfo.InvariantCulture);
                return true;
            case NumberKind.Int16:
                if (!short.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out short i16)) return false;
                probeValue = (i16 == short.MaxValue ? i16 - 1 : i16 + 1).ToString(CultureInfo.InvariantCulture);
                return true;
            case NumberKind.UInt16:
                if (!ushort.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort u16)) return false;
                probeValue = (u16 == ushort.MaxValue ? u16 - 1 : u16 + 1).ToString(CultureInfo.InvariantCulture);
                return true;
            case NumberKind.Int32:
                if (!int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int i32)) return false;
                probeValue = (i32 == int.MaxValue ? i32 - 1 : i32 + 1).ToString(CultureInfo.InvariantCulture);
                return true;
            case NumberKind.Int64:
                if (!long.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out long i64)) return false;
                probeValue = (i64 == long.MaxValue ? i64 - 1 : i64 + 1).ToString(CultureInfo.InvariantCulture);
                return true;
            case NumberKind.Float32:
                if (!float.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out float f32) || !float.IsFinite(f32))
                    return false;
                float nextF32 = Math.Abs(f32) >= 1_000_000f ? f32 - 1f : f32 + 1f;
                if (!float.IsFinite(nextF32) || nextF32 == f32) return false;
                probeValue = nextF32.ToString("G9", CultureInfo.InvariantCulture);
                return true;
            case NumberKind.Float64:
                if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double f64) || !double.IsFinite(f64))
                    return false;
                double nextF64 = Math.Abs(f64) >= 1_000_000_000d ? f64 - 1d : f64 + 1d;
                if (!double.IsFinite(nextF64) || nextF64 == f64) return false;
                probeValue = nextF64.ToString("G17", CultureInfo.InvariantCulture);
                return true;
            default:
                return false;
        }
    }

    public static bool TryComputeEngineProbeValue(string fieldType, string currentValue, out string probeValue)
    {
        probeValue = "";
        if (string.IsNullOrWhiteSpace(fieldType) || string.IsNullOrWhiteSpace(currentValue))
            return false;
        string t = fieldType.Trim().ToLowerInvariant();
        string v = currentValue.Trim();

        if (t is "bool" or "boolean")
        {
            if (v.Equals("true", StringComparison.OrdinalIgnoreCase) || v == "1") { probeValue = "false"; return true; }
            if (v.Equals("false", StringComparison.OrdinalIgnoreCase) || v == "0") { probeValue = "true"; return true; }
            return false;
        }
        if (t is "int" or "int32" or "i32") return TryComputeProbeValue(NumberKind.Int32, v, out probeValue);
        if (t is "uint" or "uint32" or "u32")
        {
            if (!uint.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint u32)) return false;
            probeValue = (u32 == uint.MaxValue ? u32 - 1 : u32 + 1).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (t is "long" or "int64" or "i64") return TryComputeProbeValue(NumberKind.Int64, v, out probeValue);
        if (t is "ulong" or "uint64" or "u64")
        {
            if (!ulong.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong u64)) return false;
            probeValue = (u64 == ulong.MaxValue ? u64 - 1 : u64 + 1).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (t is "short" or "int16" or "i16") return TryComputeProbeValue(NumberKind.Int16, v, out probeValue);
        if (t is "ushort" or "uint16" or "u16") return TryComputeProbeValue(NumberKind.UInt16, v, out probeValue);
        if (t is "sbyte" or "int8" or "i8")
        {
            if (!sbyte.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out sbyte i8)) return false;
            probeValue = (i8 == sbyte.MaxValue ? i8 - 1 : i8 + 1).ToString(CultureInfo.InvariantCulture);
            return true;
        }
        if (t is "byte" or "uint8" or "u8") return TryComputeProbeValue(NumberKind.Byte, v, out probeValue);
        if (t is "float" or "float32" or "single" or "f32") return TryComputeProbeValue(NumberKind.Float32, v, out probeValue);
        if (t is "double" or "float64" or "f64") return TryComputeProbeValue(NumberKind.Float64, v, out probeValue);
        return false;
    }
}
