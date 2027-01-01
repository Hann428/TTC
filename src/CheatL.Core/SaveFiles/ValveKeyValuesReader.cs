using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Core.SaveFiles;

// BraceSaveReader owns nesting and duplicate ordinals. Keep conditional syntax outside the scalar spans.
internal static class ValveKeyValuesReader
{
    static readonly Regex Condition = new(
        @"\A\[ *!? *\$[a-zA-Z_][a-zA-Z_0-9]*(?: *(?:\|\||&&) *!? *\$[a-zA-Z_][a-zA-Z_0-9]*)* *\]\z",
        RegexOptions.NonBacktracking | RegexOptions.CultureInvariant);

    internal static int AfterCondition(byte[] bytes, int start)
    {
        int end = bytes.AsSpan(start, Math.Min(bytes.Length - start, 256)).IndexOf((byte)']');
        if (end < 0 || !Condition.IsMatch(SaveFormatDetector.Utf8.GetString(bytes, start, end + 1)))
            throw new InvalidDataException("无法确认 KeyValues 条件标记的边界。");
        return start + end + 1;
    }

    internal static bool TryUnquote(string raw, out string value)
    {
        value = raw;
        if (!raw.Contains('\\')) return true;
        var text = new StringBuilder(raw.Length);
        for (int i = 0; i < raw.Length; i++)
        {
            if (raw[i] == '\\' && (++i >= raw.Length || raw[i] is not ('\\' or '"'))) return false;
            text.Append(raw[i]);
        }
        value = text.ToString();
        return true;
    }

    internal static byte[] QuoteContents(string input) =>
        SaveFormatDetector.Utf8.GetBytes(input.Replace("\\", "\\\\").Replace("\"", "\\\""));
}
