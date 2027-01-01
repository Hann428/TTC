using System.Globalization;

namespace CheatL.Core;

/// <summary>
/// A single scalar slot read inside one unit of a detected SLG / party stride array.
/// </summary>
public sealed record NativeStrideSlot(
    int RelativeOffsetBytes,
    string RelativeOffset,
    ulong Address,
    NumberKind Kind,
    string Value,
    double NumericValue,
    string Label);

/// <summary>
/// One unit (character/actor/squad entry) recovered along a fixed struct stride.
/// </summary>
public sealed record NativeStrideUnit(
    int UnitIndex,
    ulong AnchorAddress,
    string AnchorValue,
    double AnchorNumericValue,
    IReadOnlyList<NativeStrideSlot> Slots);

/// <summary>
/// Compact read-only result of a multi-unit struct array stride analysis.
/// </summary>
public sealed record NativeStrideReport(
    ulong FirstAnchorAddress,
    int StrideBytes,
    NumberKind AnchorKind,
    bool AutoDetected,
    double SimilarityScore,
    IReadOnlyList<NativeStrideUnit> Units,
    string Summary);

/// <summary>
/// Read-only analyzer for SLG / tactical RPG / party fixed-stride character arrays.
/// Never writes target memory.
/// </summary>
public static class NativeArrayStrideAnalyzer
{
    public const int MinStrideBytes = 0x10;
    public const int MaxStrideBytes = 0x4000;
    public const int MaxUnitsLimit = 32;

    /// <summary>
    /// Validates the fixed struct stride between two user-anchored sibling unit fields (e.g. Unit #1 HP and Unit #2 HP)
    /// and expands up to <paramref name="maxUnits"/> contiguous units along that stride without writing memory.
    /// </summary>
    public static NativeStrideReport AnalyzePairStride(
        IMemorySource memory,
        ulong firstAddress,
        ulong secondAddress,
        NumberKind anchorKind,
        int maxUnits = 12,
        IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Label)>? templateSlots = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!Enum.IsDefined(anchorKind)) throw new ArgumentOutOfRangeException(nameof(anchorKind));
        if (maxUnits is < 2 or > MaxUnitsLimit) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        if (!memory.IsAlive)
            throw new InvalidOperationException("目标进程已退出，无法展开步长阵列。");
        if (firstAddress == secondAddress)
            throw new ArgumentException("两个参考地址相同，请分别选择两位不同单位的同类字段。");

        ulong start = Math.Min(firstAddress, secondAddress);
        ulong next = Math.Max(firstAddress, secondAddress);
        ulong diff = next - start;
        ulong alignMask = anchorKind is NumberKind.Int16 or NumberKind.UInt16 ? 1UL : 3UL;
        if (diff < (ulong)MinStrideBytes || diff > (ulong)MaxStrideBytes || (diff & alignMask) != 0)
            throw new InvalidOperationException($"两地址间距 0x{diff:X} 超出合理结构体步长范围（0x{MinStrideBytes:X}..0x{MaxStrideBytes:X} 且 {(alignMask + 1)} 字节对齐）。");

        int stride = (int)diff;
        var templates = NormalizeTemplates(templateSlots, anchorKind);
        double similarity = MeasureStructCongruence(memory, start, next, anchorKind, stride);
        var units = ExpandUnits(memory, start, stride, anchorKind, maxUnits, templates);
        if (units.Count < 2)
            throw new InvalidOperationException("按该步长仅能读取到不足 2 个有效单位，请核对两个参考地址是否属于同类实体。");

        string summary = $"双地址步长 +0x{stride:X}（{stride}B），结构匹配度 {similarity:P0}，共读出 {units.Count} 个连续单位（只读）。";
        return new NativeStrideReport(start, stride, anchorKind, AutoDetected: false, similarity, units, summary);
    }

    /// <summary>
    /// Bounded read-only auto-detection of a repeating struct stride around a single confirmed anchor address.
    /// Scans forward within the same contiguous readable memory region for congruent neighbor layouts.
    /// </summary>
    public static NativeStrideReport? DetectAutoStride(
        IMemorySource memory,
        ulong anchorAddress,
        NumberKind anchorKind,
        int maxUnits = 12,
        int minStride = 0x20,
        int maxStride = 0x1000,
        IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Label)>? templateSlots = null)
    {
        ArgumentNullException.ThrowIfNull(memory);
        if (!Enum.IsDefined(anchorKind)) throw new ArgumentOutOfRangeException(nameof(anchorKind));
        if (maxUnits is < 2 or > MaxUnitsLimit) throw new ArgumentOutOfRangeException(nameof(maxUnits));
        minStride = Math.Clamp(minStride, MinStrideBytes, MaxStrideBytes);
        maxStride = Math.Clamp(maxStride, minStride, MaxStrideBytes);
        if (!memory.IsAlive || anchorAddress == 0) return null;

        int anchorSize = Numbers.Size(anchorKind);
        if (!TryReadPlausibleScalar(memory, anchorAddress, anchorKind, out _, out double anchorVal))
            return null;

        // Read a small probe window right around the anchor to establish structural signature.
        var anchorNeighbors = NativeStructureClusterer.InspectNeighborhood(memory, anchorAddress, anchorKind, beforeBytes: 16, afterBytes: 48);
        var probeOffsets = anchorNeighbors
            .Where(s => s.OffsetBytes is >= -16 and <= 48 && s.OffsetBytes != 0)
            .GroupBy(s => s.OffsetBytes)
            .Select(g => g.First())
            .Take(6)
            .ToArray();

        int bestStride = 0;
        double bestScore = 0;
        int bestCount = 0;

        int strideStep = anchorKind is NumberKind.Int16 or NumberKind.UInt16 ? 2 : 4;
        for (int stride = (minStride + strideStep - 1) & ~(strideStep - 1); stride <= maxStride; stride += strideStep)
        {
            ulong second = anchorAddress + (ulong)stride;
            if (second < anchorAddress) break;
            if (!TryReadPlausibleScalar(memory, second, anchorKind, out _, out double val2))
                continue;
            if (anchorVal != 0 && val2 == 0) continue;
            if (!ReasonablePeerMagnitude(anchorVal, val2, anchorKind))
                continue;

            // Require structural congruence on at least 2 consecutive steps when possible.
            double sim12 = probeOffsets.Length > 0
                ? MeasureProbeMatch(memory, second, probeOffsets, requireNonZeroPeer: true)
                : 0.6;
            if (sim12 < 0.5) continue;

            // Check 3rd unit to eliminate accidental single-hit coincidences.
            int chain = 2;
            double score = sim12;
            ulong third = second + (ulong)stride;
            if (third > second && TryReadPlausibleScalar(memory, third, anchorKind, out _, out double val3)
                && (anchorVal == 0 || val3 != 0)
                && ReasonablePeerMagnitude(anchorVal, val3, anchorKind))
            {
                double sim13 = probeOffsets.Length > 0 ? MeasureProbeMatch(memory, third, probeOffsets, requireNonZeroPeer: true) : 0.6;
                if (sim13 >= 0.5)
                {
                    chain = 3;
                    score = (sim12 + sim13) * 0.5 + 0.15;
                }
            }
            if (probeOffsets.Length == 0 && chain < 3) continue;

            if (score > bestScore + 0.01 || (Math.Abs(score - bestScore) <= 0.01 && chain > bestCount))
            {
                bestScore = score;
                bestStride = stride;
                bestCount = chain;
            }
        }

        if (bestStride == 0) return null;

        var templates = NormalizeTemplates(templateSlots, anchorKind);
        var units = ExpandUnits(memory, anchorAddress, bestStride, anchorKind, maxUnits, templates);
        if (units.Count < 2) return null;

        double clamped = Math.Clamp(bestScore, 0, 1);
        string summary = $"自动探得步长 +0x{bestStride:X}（{bestStride}B），匹配度 {clamped:P0}，连续读出 {units.Count} 个同构单位（只读·待核对）。";
        return new NativeStrideReport(anchorAddress, bestStride, anchorKind, AutoDetected: true, clamped, units, summary);
    }

    static List<(int OffsetBytes, NumberKind Kind, string Label)> NormalizeTemplates(
        IReadOnlyList<(int OffsetBytes, NumberKind Kind, string Label)>? templateSlots,
        NumberKind anchorKind)
    {
        var list = new List<(int OffsetBytes, NumberKind Kind, string Label)>
        {
            (0, anchorKind, "主锚点")
        };
        if (templateSlots != null)
        {
            foreach (var item in templateSlots.Take(16))
            {
                if (item.OffsetBytes == 0 && item.Kind == anchorKind) continue;
                if (item.OffsetBytes is < -0x200 or > 0x400) continue;
                list.Add((item.OffsetBytes, item.Kind, string.IsNullOrWhiteSpace(item.Label) ? FormatOffset(item.OffsetBytes) : item.Label.Trim()));
            }
        }
        return list;
    }

    static List<NativeStrideUnit> ExpandUnits(
        IMemorySource memory,
        ulong firstAddress,
        int stride,
        NumberKind anchorKind,
        int maxUnits,
        List<(int OffsetBytes, NumberKind Kind, string Label)> templates)
    {
        var units = new List<NativeStrideUnit>();
        if (!TryReadPlausibleScalar(memory, firstAddress, anchorKind, out _, out double firstVal))
            return units;

        for (int index = 0; index < maxUnits; index++)
        {
            ulong offset = (ulong)index * (ulong)stride;
            if (ulong.MaxValue - firstAddress < offset) break;
            ulong anchor = firstAddress + offset;
            if (!TryReadPlausibleScalar(memory, anchor, anchorKind, out string anchorText, out double anchorVal))
                break;
            if (index >= 2 && !ReasonablePeerMagnitude(firstVal, anchorVal, anchorKind) && anchorVal == 0)
                break;

            var slots = new List<NativeStrideSlot>(templates.Count);
            foreach (var (rel, kind, label) in templates)
            {
                if (rel < 0 && anchor < (ulong)(-rel)) continue;
                ulong slotAddr = rel >= 0 ? anchor + (ulong)rel : anchor - (ulong)(-rel);
                if (TryReadScalar(memory, slotAddr, kind, out string text, out double num))
                {
                    slots.Add(new NativeStrideSlot(rel, FormatOffset(rel), slotAddr, kind, text, num, label));
                }
            }
            if (slots.Count == 0) break;
            if (index >= 2 && firstVal != 0 && slots.All(s => s.NumericValue == 0))
                break;
            units.Add(new NativeStrideUnit(index + 1, anchor, anchorText, anchorVal, slots));
        }

        return units;
    }

    static double MeasureStructCongruence(IMemorySource memory, ulong first, ulong second, NumberKind kind, int stride)
    {
        int probeAfter = Math.Min(64, Math.Max(16, stride - 4));
        var n1 = NativeStructureClusterer.InspectNeighborhood(memory, first, kind, beforeBytes: 16, afterBytes: probeAfter)
            .GroupBy(s => s.OffsetBytes).Select(g => g.First()).Take(8).ToArray();
        if (n1.Length == 0)
            return TryReadPlausibleScalar(memory, second, kind, out _, out _) ? 0.65 : 0.0;
        return MeasureProbeMatch(memory, second, n1);
    }

    static double MeasureProbeMatch(IMemorySource memory, ulong candidateAnchor,
        IReadOnlyList<NativeNeighborSlot> probeOffsets, bool requireNonZeroPeer = false)
    {
        int matched = 0;
        foreach (var slot in probeOffsets)
        {
            if (slot.OffsetBytes < 0 && candidateAnchor < (ulong)(-slot.OffsetBytes)) continue;
            ulong addr = slot.OffsetBytes >= 0 ? candidateAnchor + (ulong)slot.OffsetBytes : candidateAnchor - (ulong)(-slot.OffsetBytes);
            if (TryReadPlausibleScalar(memory, addr, slot.Kind, out _, out double val)
                && (!requireNonZeroPeer || slot.NumericValue == 0 || val != 0)
                && ReasonablePeerMagnitude(slot.NumericValue, val, slot.Kind))
            {
                matched++;
            }
        }
        return probeOffsets.Count == 0 ? 0.0 : (double)matched / probeOffsets.Count;
    }

    static bool TryReadScalar(IMemorySource memory, ulong address, NumberKind kind, out string text, out double value)
    {
        text = "";
        value = 0;
        int size = Numbers.Size(kind);
        var buf = new byte[size];
        if (!memory.Read(address, buf, size)) return false;
        double decoded = Numbers.Decode(buf, kind);
        if (!double.IsFinite(decoded)) return false;
        value = decoded;
        text = Numbers.Format(buf, kind);
        return true;
    }

    static bool TryReadPlausibleScalar(IMemorySource memory, ulong address, NumberKind kind, out string text, out double value)
    {
        if (!TryReadScalar(memory, address, kind, out text, out value)) return false;
        return kind switch
        {
            NumberKind.Int32 => value is >= -1_000_000_000 and <= 2_000_000_000,
            NumberKind.Int64 => value is >= -1_000_000_000_000 and <= 1_000_000_000_000,
            NumberKind.Int16 => value is >= -32768 and <= 32767,
            NumberKind.UInt16 => value is >= 0 and <= 65535,
            NumberKind.Byte => value is >= 0 and <= 255,
            NumberKind.Float32 or NumberKind.Float64 => Math.Abs(value) <= 1_000_000_000 && (value == 0 || Math.Abs(value) >= 1e-4),
            _ => false
        };
    }

    static bool ReasonablePeerMagnitude(double a, double b, NumberKind kind)
    {
        if (a == 0 && b == 0) return true;
        if ((a >= 0 && b < 0) || (a < 0 && b >= 0))
            return Math.Abs(a) <= 100 && Math.Abs(b) <= 100;
        double hi = Math.Max(Math.Abs(a), Math.Abs(b));
        double lo = Math.Min(Math.Abs(a), Math.Abs(b));
        if (hi == 0) return true;
        if (lo == 0) return hi <= 100_000;
        double ratio = hi / lo;
        return kind is NumberKind.Float32 or NumberKind.Float64 ? ratio <= 200 : ratio <= 1000;
    }

    static string FormatOffset(int offset) =>
        offset >= 0 ? $"+0x{offset:X2}" : $"-0x{-offset:X2}";
}
