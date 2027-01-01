using System.Globalization;
using System.Numerics;

namespace CheatL.Core.SaveFiles;

public enum SaveBatchOperation { Set, Multiply, Add }

/// <summary>Plans one draft change set. The caller supplies the visible rows and their current drafts.</summary>
public static class FilteredSaveBatch
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    static InvalidDataException Bad() => new("Invalid batch value, bounds or selection.");

    // Keep numbers as scaled integers until the format's actual encoder validates them.
    readonly record struct Exact(BigInteger Units, int Scale)
    {
        public static Exact Read(string raw)
        {
            if (raw.Length is < 1 or > 2500 || !char.IsAsciiDigit(raw[0])) throw Bad();
            int point = raw.IndexOf('.');
            if (point == raw.Length - 1 || point == 0 || raw[0] == '0' && raw.Length > 1 && point != 1) throw Bad();
            string digits = point < 0 ? raw : raw.Remove(point, 1);
            if (digits.AsSpan().IndexOfAnyExceptInRange('0', '9') >= 0 ||
                !BigInteger.TryParse(digits, NumberStyles.None, Inv, out var units)) throw Bad();
            return new(units, point < 0 ? 0 : raw.Length - point - 1);
        }

        public Exact Sum(Exact b)
        {
            int scale = Math.Max(Scale, b.Scale);
            return new(Units * BigInteger.Pow(10, scale - Scale) + b.Units * BigInteger.Pow(10, scale - b.Scale), scale);
        }

        public string Format()
        {
            string digits = BigInteger.Abs(Units).ToString(Inv);
            string sign = Units.Sign < 0 ? "-" : "";
            if (Scale == 0) return sign + digits;
            digits = digits.PadLeft(Scale + 1, '0');
            return sign + digits.Insert(digits.Length - Scale, ".").TrimEnd('0').TrimEnd('.');
        }
    }

    static string Unquote(string s) => s.Length >= 2 && s[0] == '"' && s[^1] == '"' ? s[1..^1] : s;

    internal static decimal? Difference(string before, string after)
    {
        before = Unquote(before);
        after = Unquote(after);
        if (long.TryParse(before, NumberStyles.AllowLeadingSign, Inv, out long a) &&
            long.TryParse(after, NumberStyles.AllowLeadingSign, Inv, out long b)) return (decimal)b - a;
        if (before.Length > 2500 || after.Length > 2500) return null;
        try
        {
            // Difference may be small even when each exact fixed-point value exceeds decimal.
            if (before.Length > 28 || after.Length > 28)
            {
                static Exact Signed(string raw)
                {
                    if (!raw.StartsWith('-')) return Exact.Read(raw);
                    var x = Exact.Read(raw[1..]);
                    return new(-x.Units, x.Scale);
                }
                var x = Signed(before);
                var value = Signed(after).Sum(new(-x.Units, x.Scale)).Format();
                return decimal.TryParse(value, NumberStyles.Number, Inv, out var d) && d.ToString(Inv) == value ? d : null;
            }
            if (decimal.TryParse(before, NumberStyles.Float, Inv, out var left) &&
                decimal.TryParse(after, NumberStyles.Float, Inv, out var right))
                return right - left;
        }
        catch (Exception e) when (e is OverflowException or InvalidDataException) { }
        return null;
    }

    public static IReadOnlyDictionary<string,string> Plan(SaveDocument document, SaveFieldNode selected,
        IEnumerable<(SaveFieldNode Field,string Draft)> visible, SaveBatchOperation operation, string operand)
    {
        if (!selected.CanEdit || selected.Children.Count != 0 || !Enum.IsDefined(operation)) throw Bad();
        Exact factor = Exact.Read(operand.Trim());
        var result = new Dictionary<string,string>(StringComparer.Ordinal);
        bool hasAnchor = false;
        int count = 0;
        long budget = 0;
        // Only indices of real sequences are interchangeable. A numeric object key is still a literal key.
        var patterns = new Dictionary<string,string>(StringComparer.Ordinal);
        void Walk(IReadOnlyList<SaveFieldNode> nodes, string prefix, bool sequence)
        {
            foreach (var n in nodes)
            {
                if (n.Children.Count == 0 && (!n.CanEdit || n.ValueType != selected.ValueType)) continue;
                string path = sequence ? prefix + "/#" : SaveTree.Path(prefix, ":" + n.DisplayKey);
                if (n.Children.Count == 0) patterns.Add(n.Path, path);
                else Walk(n.Children, path, n.ValueType is "Array" or "List" or "Tuple" or "Sequence");
            }
        }
        Walk(document.Fields, "", false);
        if (!patterns.TryGetValue(selected.Path, out string? pattern)) throw Bad();
        foreach (var (node, draft) in visible)
        {
            if (!node.CanEdit || node.ValueType != selected.ValueType ||
                !patterns.TryGetValue(node.Path, out var shape) || shape != pattern) continue;
            if (++count > 150_000 || !document.Layout.Slots.TryGetValue(node.Path, out var slot) ||
                !ReferenceEquals(node, slot.Field)) throw Bad();
            hasAnchor |= ReferenceEquals(node, selected);
            string raw = Unquote(draft);
            var prior = Exact.Read(raw);
            var next = operation switch
            {
                SaveBatchOperation.Set => factor,
                SaveBatchOperation.Add => prior.Sum(factor),
                _ => new Exact(prior.Units * factor.Units, prior.Scale + factor.Scale)
            };
            string value = next.Format();
            if (value.Length > 2500 || (budget += value.Length) > SaveFormatDetector.MaximumBytes) throw Bad();
            if (node.ValueType is "Number" or "Integer" or "String" && !Unquote(node.RawValue).Contains('.') && value.Contains('.'))
                throw Bad();
            if (node.ValueType is "Float" or "Float32" or "Float64" && !value.Contains('.')) value += ".0";
            if (Unquote(node.RawValue) != node.RawValue) value = "\"" + value + "\"";
            var (normalized, _) = slot.Encode(value);
            if (!result.TryAdd(node.Path, normalized)) throw Bad();
        }
        if (!hasAnchor) throw Bad();
        return result;
    }
}
