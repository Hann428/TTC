using System.Buffers.Binary;
using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

internal static class PlayerPrefsScalar
{
    const uint StringKind = 1, BinaryKind = 3, DwordKind = 4;
    static readonly UnicodeEncoding RegistryText = new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: true);
    static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    internal sealed record Scalar(string Type, string Value);

    internal static bool IsUnityValue(string name) => DecodeName(name) != null;
    internal static string DisplayName(string raw) => DecodeName(raw) ?? (raw.Length == 0 ? "（默认值）" : raw);

    internal static bool IsHidden(string name) =>
        name.StartsWith("Screenmanager", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("unity.", StringComparison.OrdinalIgnoreCase)
        || name.Equals("UnityGraphicsQuality", StringComparison.OrdinalIgnoreCase);

    static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    static string? DecodeName(string raw)
    {
        int separator = raw.LastIndexOf("_h", StringComparison.Ordinal);
        if (separator <= 0 || !uint.TryParse(raw.AsSpan(separator + 2), NumberStyles.None, Invariant, out uint expected))
            return null;
        string key = raw[..separator];
        uint hash = 5381;
        foreach (byte b in Encoding.UTF8.GetBytes(key))
            hash = unchecked(hash * 33 ^ b);
        return hash == expected && raw.AsSpan(separator + 2).SequenceEqual(hash.ToString(Invariant)) ? key : null;
    }

    static bool LooksLikeNullTerminatedUtf8String(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2 || bytes[^1] != 0) return false;
        try
        {
            string text = StrictUtf8.GetString(bytes[..^1]);
            return text.Length > 0 && !text.Any(char.IsControl);
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    internal static Scalar? Decode(PlayerPrefsValue stored)
    {
        var bytes = stored.Bytes.AsSpan();
        switch (stored.Kind)
        {
            case DwordKind when bytes.Length == 4:
                return new("Int32", BinaryPrimitives.ReadInt32LittleEndian(bytes).ToString(Invariant));
            case BinaryKind when bytes.Length == 4:
                if (LooksLikeNullTerminatedUtf8String(bytes)) return null;
                float single = BinaryPrimitives.ReadSingleLittleEndian(bytes);
                return float.IsFinite(single) ? new("Single", single.ToString("R", Invariant)) : null;
            case BinaryKind when bytes.Length == 8:
                if (LooksLikeNullTerminatedUtf8String(bytes)) return null;
                double number = BinaryPrimitives.ReadDoubleLittleEndian(bytes);
                return double.IsFinite(number) ? new("Double", number.ToString("R", Invariant)) : null;
            case StringKind when bytes.Length is >= 2 and <= ((SaveFormatDetector.MaximumTargetLength + 1) * 2)
                && bytes.Length % 2 == 0 && bytes[^2] == 0 && bytes[^1] == 0:
                try
                {
                    string text = RegistryText.GetString(bytes[..^2]);
                    return text.Any(char.IsControl) ? null : new("String", text);
                }
                catch (DecoderFallbackException) { return null; }
            default:
                return null;
        }
    }

    internal static PlayerPrefsValue Encode(PlayerPrefsValue original, string target)
    {
        if (target is not { Length: <= SaveFormatDetector.MaximumTargetLength } || target.Any(char.IsControl))
            throw new InvalidDataException("PlayerPrefs 目标值超长或含控制字符。");
        RequireValidText(target);
        byte[] bytes;
        switch (Decode(original)?.Type)
        {
            case "Int32" when int.TryParse(target, NumberStyles.Integer, Invariant, out int integer):
                bytes = new byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(bytes, integer);
                break;
            case "Single" when float.TryParse(target, NumberStyles.Float, Invariant, out float single) && float.IsFinite(single):
                bytes = new byte[4];
                BinaryPrimitives.WriteSingleLittleEndian(bytes, single);
                break;
            case "Double" when double.TryParse(target, NumberStyles.Float, Invariant, out double number) && double.IsFinite(number):
                bytes = new byte[8];
                BinaryPrimitives.WriteDoubleLittleEndian(bytes, number);
                break;
            case "String":
                bytes = RegistryText.GetBytes(target + "\0");
                break;
            default:
                throw new InvalidDataException("拟改值不符合 PlayerPrefs 原类型。");
        }
        var result = original with { Bytes = bytes };
        if (Decode(result) == null)
            throw new InvalidDataException("拟改浮点字节表示与字符串启发冲突，已拒绝改写。");
        return result;
    }

    internal static void RequireValidText(string text)
    {
        try { _ = RegistryText.GetByteCount(text); }
        catch (EncoderFallbackException error) { throw new InvalidDataException("PlayerPrefs 文本编码无效。", error); }
    }
}
