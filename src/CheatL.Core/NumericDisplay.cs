using System.Globalization;

namespace CheatL.Core;

public enum NumericDisplayMode { Decimal, Hexadecimal, Signed, Unsigned }

/// <summary>Formats an observed fixed-width integer for display without changing its raw value or declared storage type.</summary>
public static class NumericDisplay
{
    public static string Format(string value, string? typeName, NumericDisplayMode mode) =>
        mode != NumericDisplayMode.Decimal && Enum.TryParse<NumberKind>(typeName, out var kind)
            && Enum.GetName(kind) == typeName ? Format(value, kind, mode) : value;

    public static string Format(string value, NumberKind kind, NumericDisplayMode mode)
    {
        if (mode == NumericDisplayMode.Decimal || kind is NumberKind.Float32 or NumberKind.Float64
            || value.Length is < 1 or > 20)
            return value;

        var digits = value.AsSpan(value[0] is '-' or '+' ? 1 : 0);
        if (digits.IsEmpty || digits.IndexOfAnyExceptInRange('0', '9') >= 0
            || !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out long number))
            return value;

        ulong? bits = kind switch
        {
            NumberKind.Byte when number is >= byte.MinValue and <= byte.MaxValue => (byte)number,
            NumberKind.Int16 when number is >= short.MinValue and <= short.MaxValue => unchecked((ushort)number),
            NumberKind.UInt16 when number is >= ushort.MinValue and <= ushort.MaxValue => (ushort)number,
            NumberKind.Int32 when number is >= int.MinValue and <= int.MaxValue => unchecked((uint)number),
            NumberKind.Int64 => unchecked((ulong)number),
            _ => null
        };
        if (bits is not ulong rawBits) return value;

        int size = Numbers.Size(kind);
        var culture = CultureInfo.InvariantCulture;
        return mode switch
        {
            NumericDisplayMode.Hexadecimal => size switch
            {
                1 => $"0x{rawBits:X2}", 2 => $"0x{rawBits:X4}", 4 => $"0x{rawBits:X8}", _ => $"0x{rawBits:X16}"
            },
            NumericDisplayMode.Signed => SignExtend(rawBits, size).ToString(culture),
            NumericDisplayMode.Unsigned => rawBits.ToString(culture),
            _ => value
        };
    }

    static long SignExtend(ulong bits, int size)
    {
        int shift = (sizeof(long) - size) * 8;
        return unchecked((long)(bits << shift)) >> shift;
    }
}
