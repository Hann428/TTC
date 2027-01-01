using System.Globalization;

namespace CheatL.Core;

// Declarative relative location only. No value, PID, absolute address, path, lock or action.
public sealed record QuickPointerPin(string Module, ulong Rva, long[] Offsets)
{
    internal void Validate()
    {
        if (Module is not {Length: > 4 and <= 128} || Module.Trim() != Module ||
            !Module.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' or ' ' or '(' or ')') ||
            Module.StartsWith('.') || Module.Contains("..") ||
            !(Module.EndsWith(".dll",StringComparison.OrdinalIgnoreCase) || Module.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) ||
            Rva > int.MaxValue || Offsets is not {Length: >= 1 and <= 3} || Offsets.Any(x => x is < -8192 or > 8192))
            throw new InvalidDataException();
    }

    public TtcPack ToPack(string fingerprint, NumberKind kind, string label)
    {
        Validate();
        var copy = this with { Offsets = Offsets.ToArray() };
        return new("generic",fingerprint,[new("Quick.Scalar",label,kind.ToString()) { Pin = copy }]);
    }

    // Only the explicit preview in the pointer window may resolve this format.
    public static (QuickPointerPin Pin, NumberKind Kind, string Label) FromPack(TtcPack pack, string? fingerprint)
    {
        if (pack.Fingerprint != fingerprint || pack.Fields is not [{ Pin: { } pin } field] ||
            string.IsNullOrEmpty(fingerprint)) throw new InvalidDataException();
        pin.Validate();
        return (pin, Enum.Parse<NumberKind>(field.Type), field.Label);
    }

    public PointerChainResult Preview(Scanner source, NumberKind kind)
    {
        Validate();
        var memory = source.Memory;
        if (!memory.IsAlive || memory.Modules.Where(m => m.Name.Equals(Module, StringComparison.OrdinalIgnoreCase))
             .Take(2).ToArray() is not [var module] || module.Length <= 0 ||
            Rva >= (ulong)module.Length) throw new InvalidDataException();
        string expression = $"{Module}+0x{Rva:X}";
        var offsets = Offsets.ToArray();
        var preview = source.ResolveManualAddress(expression, offsets, kind);
        if (!preview.Valid || preview.ResolvedAddress < 0x10000 || !memory.IsAlive ||
            !double.TryParse(preview.CurrentValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
            !double.IsFinite(value)) throw new InvalidDataException();
        return new(Module, Rva, offsets, preview.ResolvedAddress, expression,
            string.Join(", ", offsets.Select(x => x.ToString("X",CultureInfo.InvariantCulture))))
            { LastStartTicks = memory.StartTicks };
    }
}
