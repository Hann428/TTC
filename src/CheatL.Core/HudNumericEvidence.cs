using System.Globalization;

namespace CheatL.Core;

/// <summary>Ephemeral evidence from one foreground sample. Keys preserve the actual storage type.</summary>
public sealed class HudNumericEvidence
{
    readonly Dictionary<(NumberKind Kind, ulong Bits), VisualHudAnchor> matches = [];
    public IReadOnlyList<VisualHudAnchor> Anchors { get; }
    public static HudNumericEvidence Empty { get; } = new([]);

    public VisualHudAnchor? PrefillAmount()
    {
        var amounts = Anchors.Where(anchor => anchor.SuggestedCategory == "货币").Take(2).ToArray();
        if (amounts.Length == 0)
            amounts = Anchors.Where(anchor => anchor.SuggestedCategory == "计数").Take(2).ToArray();
        return amounts is [{ ConfidenceWeight: >= 80 } amount] ? amount : null;
    }

    public HudNumericEvidence(IReadOnlyList<VisualHudAnchor> anchors)
    {
        Anchors = anchors.Where(anchor => anchor.ConfidenceWeight > 0)
            .OrderByDescending(anchor => anchor.ConfidenceWeight).Take(64).ToArray();
        foreach (var anchor in Anchors)
        {
            decimal value = anchor.NumericValue;
            if (value == decimal.Truncate(value))
            {
                if (value is >= byte.MinValue and <= byte.MaxValue) Add(NumberKind.Byte, (byte)value);
                if (value is >= short.MinValue and <= short.MaxValue) Add(NumberKind.Int16, unchecked((ushort)(short)value));
                if (value is >= ushort.MinValue and <= ushort.MaxValue) Add(NumberKind.UInt16, (ushort)value);
                if (value is >= int.MinValue and <= int.MaxValue) Add(NumberKind.Int32, unchecked((uint)(int)value));
                if (value is >= long.MinValue and <= long.MaxValue) Add(NumberKind.Int64, unchecked((ulong)(long)value));
            }
            float single = (float)value;
            double dbl = (double)value;
            if (RoundTrips(single.ToString("R", CultureInfo.InvariantCulture), value))
                Add(NumberKind.Float32, BitConverter.SingleToUInt32Bits(single));
            if (RoundTrips(dbl.ToString("R", CultureInfo.InvariantCulture), value))
                Add(NumberKind.Float64, BitConverter.DoubleToUInt64Bits(dbl));

            void Add(NumberKind kind, ulong bits) => matches.TryAdd((kind, bits), anchor);
        }
    }

    static bool RoundTrips(string text, decimal expected) =>
        decimal.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && value == expected;

    internal VisualHudAnchor? Match(NumberKind kind, ReadOnlySpan<byte> bytes)
    {
        if (matches.Count == 0 || bytes.Length != Numbers.Size(kind)) return null;
        ulong bits = bytes.Length switch
        {
            1 => bytes[0], 2 => BitConverter.ToUInt16(bytes), 4 => BitConverter.ToUInt32(bytes), _ => BitConverter.ToUInt64(bytes)
        };
        return matches.GetValueOrDefault((kind, bits));
    }

    internal static string Describe(VisualHudAnchor anchor) =>
        $"画面同值 · {anchor.DisplayToken} · {anchor.SuggestedCategory}，归属待核对"
        + (string.IsNullOrEmpty(anchor.UnitNote) ? "" : $" · {anchor.UnitNote}");
}

public sealed record HudExactQuery(VisualHudAnchor Anchor, bool Refine);

/// <summary>One read-only search per observation, followed only by refinements on the same visible counter.</summary>
public sealed class HudExactSequence
{
    VisualHudAnchor? previousQuery;
    bool interrupted;
    public bool OwnsSearch => previousQuery != null;

    public HudExactQuery? Next(HudNumericEvidence frame, ExactSearchState state, Func<VisualHudAnchor, bool> alreadyObserved)
    {
        if (interrupted) return null;
        if (previousQuery is { } previous)
        {
            var sameCounter = frame.Anchors.Where(anchor => anchor.Region == previous.Region
                && anchor.TrackKey == previous.TrackKey && anchor.SuggestedCategory == previous.SuggestedCategory).Take(2).ToArray();
            if (sameCounter.Length != 1 || sameCounter[0].ConfidenceWeight < 80)
            {
                interrupted = true;
                return null;
            }
            var current = sameCounter[0];
            return !state.Searching && state.Complete && !state.Overflow && state.Matches > 0
                && current.NumericValue != previous.NumericValue
                ? new(current, true) : null;
        }
        if (state.Searching || state.Complete || state.Overflow) return null;
        var target = frame.Anchors.FirstOrDefault(anchor => anchor.ConfidenceWeight >= 80
            && anchor.NumericValue is not (>= -1 and <= 1)
            && !string.IsNullOrWhiteSpace(anchor.TrackKey)
            && frame.Anchors.Count(other => other.TrackKey == anchor.TrackKey && other.Region == anchor.Region) == 1);
        return target != null && !alreadyObserved(target) ? new(target, false) : null;
    }

    public void Started(HudExactQuery query) => previousQuery = query.Anchor;
    public void Interrupt() => interrupted = true;
}
