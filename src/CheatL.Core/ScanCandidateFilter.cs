using System.Globalization;

namespace CheatL.Core;

public enum ScanCandidateTypes { All, Integer, FloatingPoint }

/// <summary>Filters the candidate display without narrowing the active scan or changing candidate bindings.</summary>
public sealed record ScanCandidateFilter(
    ScanCandidateTypes Types = ScanCandidateTypes.All,
    bool Nonnegative = false,
    bool HideNoise = false,
    string? Keyword = null,
    ScanCandidateRange Range = default,
    bool ChangedOnly = false)
{
    internal bool RequiresCurrentSample => Range.IsActive || ChangedOnly;

    internal bool AllowsValue(NumberKind kind, ReadOnlySpan<byte> sample, bool fresh = true, bool changed = false)
    {
        bool floatingPoint = kind is NumberKind.Float32 or NumberKind.Float64;
        if ((Types == ScanCandidateTypes.Integer && floatingPoint)
            || (Types == ScanCandidateTypes.FloatingPoint && !floatingPoint)
            || (RequiresCurrentSample && !fresh) || (ChangedOnly && !changed))
            return false;
        if (!Nonnegative && !HideNoise && !RequiresCurrentSample) return true;
        if (sample.Length != Numbers.Size(kind)) return false;

        double value = Numbers.Decode(sample, kind);
        if (!double.IsFinite(value) || (Nonnegative && value < 0) || !Range.Contains(kind, sample, value)) return false;
        if (!HideNoise) return true;

        double magnitude = Math.Abs(value);
        return magnitude <= 1_000_000_000_000
            && (!floatingPoint || magnitude == 0 || magnitude >= 0.00001);
    }
}

public readonly record struct ScanCandidateRange
{
    readonly Bound? minimum;
    readonly Bound? maximum;

    ScanCandidateRange(Bound? minimum, Bound? maximum)
    {
        this.minimum = minimum;
        this.maximum = maximum;
    }

    public bool IsActive => minimum.HasValue || maximum.HasValue;

    public static ScanCandidateRange Parse(string? minimum, string? maximum)
    {
        var lower = Bound.Parse(minimum);
        var upper = Bound.Parse(maximum);
        return lower is { } left && upper is { } right && left.CompareTo(right) > 0
            ? default : new(lower, upper);
    }

    internal bool Contains(NumberKind kind, ReadOnlySpan<byte> bytes, double value)
    {
        // A double cannot distinguish adjacent Int64 samples above its integer precision limit.
        if (kind == NumberKind.Int64 && IsActive)
        {
            long integer = BitConverter.ToInt64(bytes);
            return (minimum?.CompareTo(integer) ?? 0) <= 0 && (maximum?.CompareTo(integer) ?? 0) >= 0;
        }
        return (minimum is not { } lower || value >= lower.Number)
            && (maximum is not { } upper || value <= upper.Number);
    }

    readonly record struct Bound(double Number, decimal? Exact)
    {
        internal static Bound? Parse(string? text)
        {
            const NumberStyles style = NumberStyles.Float;
            var culture = CultureInfo.InvariantCulture;
            if (!double.TryParse(text, style, culture, out double number) || !double.IsFinite(number))
                return null;
            decimal? exact = decimal.TryParse(text, style, culture, out decimal parsed)
                && (parsed != 0 || number == 0) ? parsed : null;
            return new(number, exact);
        }

        internal int CompareTo(Bound other) => Exact is { } left && other.Exact is { } right
            ? left.CompareTo(right) : Number.CompareTo(other.Number);

        internal int CompareTo(long value) => Exact is { } exact
            ? exact.CompareTo((decimal)value) : Number.CompareTo((double)value);
    }
}
