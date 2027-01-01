namespace CheatL.Core;

public sealed record NativeObservationSummary(int SampledSlots, int ZeroValues, int DistinctValues,
    int PointerWidthBytes, int ObservedLeads, IReadOnlyList<string> ValueTypes)
{
    public static NativeObservationSummary From(NativeCandidateStructure structure)
    {
        var slots = structure.Neighbors.Take(16).ToArray();
        return new(slots.Length, slots.Count(s => s.NumericValue == 0),
            slots.Select(s => (s.Kind, s.Value)).Distinct().Count(), structure.PointerWidthBytes,
            Math.Min(structure.PointerLeads.Count, 4), slots.Select(s => s.Kind.ToString()).Distinct().Order().ToArray());
    }

    public string Describe() => $"本轮只读观察 {SampledSlots} 个槽位，{ZeroValues} 个零值，{DistinctValues} 种类型和值组合。"
        + $"类型 {string.Join("、", ValueTypes)}，指针宽度 {PointerWidthBytes} 字节，有界读取发现 {ObservedLeads} 条待核线索。归属待确认。";
}
