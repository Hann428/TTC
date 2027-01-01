using System.Text;
using System.Text.RegularExpressions;

namespace CheatL.Assistant;

internal static class L0LexicalField
{
    static bool Han(char value) => value is >= '\u3400' and <= '\u4dbf' or >= '\u4e00' and <= '\u9fff';

    internal static bool IsCanonical(string value)
    {
        if (value.Length is < 1 or > 64) return false;
        int digits = 0;
        bool hasLetter = false;
        foreach (char ch in value)
        {
            if (char.IsAsciiDigit(ch))
            {
                if (++digits >= 5) return false;
                continue;
            }
            if (!char.IsAsciiLetterLower(ch) && !Han(ch)) return false;
            hasLetter = true;
            digits = 0;
        }
        return hasLetter;
    }

    internal static string FromDisplay(string? text)
    {
        if (text is null || text.Length > 256 || text.Any(char.IsControl)) return "";
        string s;
        try { s = text.Normalize(NormalizationForm.FormKC).Trim().Trim('"').Trim(); }
        catch (ArgumentException) { return ""; }
        if (s.Length is < 1 or > 90) return "";
        if (s.StartsWith("m_", StringComparison.OrdinalIgnoreCase) || s.StartsWith("b_", StringComparison.OrdinalIgnoreCase)
            || s.StartsWith("f_", StringComparison.OrdinalIgnoreCase)) s = s[2..];
        if (!s.Any(ch => char.IsAsciiLetter(ch) || Han(ch))) return "";
        s = Regex.Replace(s, @"(?<=[0-9])\.(?=[0-9])", "dot");
        s = Regex.Replace(s, @"(?<!\w)-(?=[0-9])", "minus");
        s = Regex.Replace(s, @"\+(?=[0-9])", "plus").Replace("%", "percent", StringComparison.Ordinal);
        var key = new StringBuilder(s.Length);
        foreach (char ch in s)
        {
            if (char.IsAsciiLetterOrDigit(ch) || Han(ch)) key.Append(char.ToLowerInvariant(ch));
            else if (ch is not (' ' or '_' or '(' or ')' or '+' or '.' or '-')) return "";
        }
        string token = key.ToString();
        return IsCanonical(token) ? token : "";
    }
}
