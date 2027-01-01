using System.Globalization;
using System.Numerics;
namespace CheatL.Core;

// Presentation only. The helper always validates typed raw values, not UI units.
public static class EngineValueFormat
{
    static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    // A scale is the decimal number printed by its round-trip representation.
    // Keep that meaning even for UInt64, subnormal readings and fractional scales.
    static bool Parts(string text, out BigInteger coefficient, out int power)
    {
        coefficient=0;
        power=0;
        if (text.Length is 0 or >128 || text.Contains('\0')) return false;
        int e=text.IndexOfAny(['E','e']);
        if (e>=0)
        {
            if (!int.TryParse(text.AsSpan(e+1),NumberStyles.AllowLeadingSign,Inv,out power)
                || power is < -700 or > 700) return false;
            text=text[..e];
        }
        if (text.LastIndexOfAny(['+','-'])>0) return false;
        int point=text.IndexOf('.');
        if (point>=0)
        {
            power-=text.Length-point-1;
            text=text.Remove(point,1);
        }
        return text.All(c=>char.IsAsciiDigit(c) || c is '+' or '-') &&
            BigInteger.TryParse(text,NumberStyles.AllowLeadingSign,Inv,out coefficient);
    }

    static string DecimalText(BigInteger coefficient,int power,bool negative)
    {
        if (coefficient.IsZero) return negative ? "-0" : "0";
        string digits=BigInteger.Abs(coefficient).ToString(Inv);
        int point=digits.Length+power;
        string sign=negative ? "-" : "";
        digits=digits.TrimEnd('0');
        if (point is < -12 or > 48)
            return sign+(digits.Length==1 ? digits : digits.Insert(1,"."))+"E"+(point-1).ToString(Inv);
        if (point<=0) return sign+"0."+new string('0',-point)+digits;
        return sign+(point>=digits.Length ? digits.PadRight(point,'0') : digits.Insert(point,"."));
    }

    public static string Display(EngineAttribute field, string raw)
    {
        if (raw=="—" || string.IsNullOrEmpty(raw)) return raw;
        if (field.EditScale==1) return field.EditUnit.Length>0 && double.TryParse(raw,NumberStyles.Float,Inv,out _) ? raw+field.EditUnit : raw;
        // A single-precision value may be returned as an expanded double in a snapshot.
        // Render both spellings identically, without narrowing integer or double fields.
        if (field.Type=="Float32" && float.TryParse(raw,NumberStyles.Float,Inv,out var single)
            && float.IsFinite(single)) raw=single.ToString("R",Inv);
        if (!double.IsFinite(field.EditScale) || field.EditScale<=0 ||
            !Parts(field.EditScale.ToString("R",Inv),out var scale,out int power) ||
            !Parts(raw,out var number,out int exponent)) return raw;
        return DecimalText(number*scale,exponent+power,raw.StartsWith('-'))+field.EditUnit;
    }

    static string? ScaledRaw(EngineAttribute field,string input)
    {
        if (!double.IsFinite(field.EditScale) || field.EditScale<=0 ||
            !Parts(field.EditScale.ToString("R",Inv),out var divisor,out int power) ||
            !Parts(input,out var numerator,out int exponent)) return null;
        int delta=exponent-power;
        if (delta>=0) numerator*=BigInteger.Pow(10,delta);
        else divisor*=BigInteger.Pow(10,-delta);

        if (field.Type is not ("Float32" or "Float64"))
        {
            var integral=BigInteger.DivRem(numerator,divisor,out var remainder);
            if (!remainder.IsZero || !TrainerCatalog.IsScalarField(field)) return null;
            return Raw(field with {EditScale=1,EditUnit=""},integral.ToString(Inv));
        }

        // Round exactly once to the storage precision, ties to even. Never divide
        // through a double on the Float32 path or accept a nonzero value as zero.
        bool single=field.Type=="Float32";
        if (numerator.IsZero) return input.StartsWith('-') ? "-0" : "0";
        bool negative=numerator.Sign<0;
        numerator=BigInteger.Abs(numerator);
        int log=(int)(numerator.GetBitLength()-divisor.GetBitLength());
        if (log>=0 ? numerator<(divisor<<log) : (numerator<<-log)<divisor) log--;
        int shift=Math.Max(log-(single?23:52),single?-149:-1074);
        if (shift>=0) divisor<<=shift;
        else numerator<<=-shift;
        var bits=BigInteger.DivRem(numerator,divisor,out var left);
        int half=(2*left).CompareTo(divisor);
        if (half>0 || half==0 && !bits.IsEven) bits++;
        double result=Math.ScaleB((double)(negative ? -bits : bits),shift);
        if (result==0 || !double.IsFinite(result) || single && !float.IsFinite((float)result)) return null;
        return single ? ((float)result).ToString("R",Inv) : result.ToString("R",Inv);
    }
    public static bool SameReading(EngineAttribute field,string a,string b)
    {
        if (field.Type=="Float32")
            return float.TryParse(a,NumberStyles.Float,Inv,out var x) && float.IsFinite(x)
                && float.TryParse(b,NumberStyles.Float,Inv,out var y) && x==y;
        if (field.Type=="Float64")
            return double.TryParse(a,NumberStyles.Float,Inv,out var u) && double.IsFinite(u)
                && double.TryParse(b,NumberStyles.Float,Inv,out var v) && u==v;
        return a==b;
    }

    public static string Input(EngineAttribute field)
    {
        string text=Display(field,field.Value);
        return field.EditUnit.Length>0 && text.EndsWith(field.EditUnit,StringComparison.Ordinal)?text[..^field.EditUnit.Length]:text;
    }
    public static string? VehicleCapacityAndPercent(EngineAttribute field)
    {
        if (!TrainerCatalog.IsVehicleResourceTotal(field)
            || field.RelatedQuantity is not { Amount: >= 0, Capacity: > 0 } quantity
            || !double.IsFinite(quantity.Amount) || !double.IsFinite(quantity.Capacity)
            || !double.TryParse(field.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double amount)
            || !double.IsFinite(amount) || amount < 0)
            return null;

        // Float32 uses the shortest round-tripping string, while the companion retains its double representation.
        bool sameReading = field.Type == "Float32"
            ? float.IsFinite((float)amount) && (float)amount == (float)quantity.Amount
            : amount == quantity.Amount;
        double percent = quantity.Amount / quantity.Capacity * 100;
        if (!sameReading || !double.IsFinite(percent)) return null;
        return FormattableString.Invariant($"{quantity.Capacity:G7} · {percent:0.##}%");
    }
    public static string? Raw(EngineAttribute field, string input)
    {
        if (input.Contains('\0')) return null;
        input=input.Trim();
        if (field.Type == "Bool") return input.ToLowerInvariant() switch
        {
            "true" or "1" => "true",
            "false" or "0" => "false",
            _ => null
        };
        if(field.EditUnit.Length>0 && input.EndsWith(field.EditUnit,StringComparison.Ordinal))input=input[..^field.EditUnit.Length].Trim();
        if (field.EditScale == 1 && field.Type is "Byte" or "SByte" or "Int16" or "UInt16" or "Int32" or "UInt32" or "Int64" or "UInt64")
        {
            // Validate grouping before parsing: AllowThousands also accepts malformed groups.
            if (input.Contains(','))
            {
                if (input.Length == 0) return null;
                string digits = input[0] is '+' or '-' ? input[1..] : input;
                var groups = digits.Split(',');
                if (groups[0].Length is < 1 or > 3 || groups.Skip(1).Any(group => group.Length != 3)
                    || groups.Any(group => !group.All(char.IsAsciiDigit))) return null;
            }
            if (field.Type == "UInt64")
            {
                return ulong.TryParse(input, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out ulong unsigned64)
                    ? unsigned64.ToString(CultureInfo.InvariantCulture) : null;
            }
            if (!long.TryParse(input, NumberStyles.Integer | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out long integer))
                return null;
            bool inRange = field.Type switch
            {
                "Byte" => integer is >= byte.MinValue and <= byte.MaxValue,
                "SByte" => integer is >= sbyte.MinValue and <= sbyte.MaxValue,
                "Int16" => integer is >= short.MinValue and <= short.MaxValue,
                "UInt16" => integer is >= ushort.MinValue and <= ushort.MaxValue,
                "Int32" => integer is >= int.MinValue and <= int.MaxValue,
                "UInt32" => integer is >= uint.MinValue and <= uint.MaxValue,
                _ => true
            };
            return inRange ? integer.ToString(CultureInfo.InvariantCulture) : null;
        }
        if (field.EditScale!=1) return ScaledRaw(field,input);
        if (field.EditUnit.Length==0) return input;
        return double.TryParse(input,NumberStyles.Float,Inv,out var value) && double.IsFinite(value)
            ? value.ToString("R",Inv) : null;
    }
}
