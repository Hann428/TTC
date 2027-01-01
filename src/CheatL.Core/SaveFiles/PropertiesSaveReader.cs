using System.Globalization;
using System.Text;

namespace CheatL.Core.SaveFiles;

internal static class PropertiesSaveReader
{
    static bool Space(char c) => c is ' ' or '\t' or '\f';

    internal static SaveLayout Read(byte[] bytes)
    {
        bool bom = bytes.AsSpan().StartsWith(SaveFormatDetector.Utf8Bom);
        Encoding encoding = SaveFormatDetector.Utf8;
        int offset = bom ? 3 : 0;
        string text;
        try { text = encoding.GetString(bytes.AsSpan(offset)); }
        catch (DecoderFallbackException) when (!bom)
        {
            encoding = Encoding.Latin1;
            text = encoding.GetString(bytes);
        }
        if (text.Contains('\0')) throw Invalid();
        var tree = new SaveTree(SaveFormat.Properties, bytes);
        var fields = new List<SaveFieldNode>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int start = 0;
        while (start < text.Length)
        {
            int pos = start;
            while (pos < text.Length && Space(text[pos])) pos++;
            bool comment = pos == text.Length || text[pos] is '#' or '!' or '\r' or '\n';
            int end = pos;
            int next;
            var joined = new StringBuilder();
            var spans = new List<(int Logical, int Physical)>();
            do
            {
                int line = end;
                while (end < text.Length && text[end] is not ('\r' or '\n')) end++;
                next = end;
                if (next < text.Length && text[next] == '\r') next++;
                if (next < text.Length && text[next] == '\n') next++;
                if (comment) break;
                int tail = end;
                while (tail > line && text[tail-1] == '\\') tail--;
                bool more = (end-tail)%2 != 0;
                spans.Add((joined.Length, line));
                joined.Append(text,line,end-line-(more ? 1 : 0));
                if (!more) break;
                if (next == text.Length || spans.Count > 64) throw Invalid();
                end = next;
                while (end < text.Length && Space(text[end])) end++;
            } while (true);
            if (!comment)
            {
                string logical = joined.ToString();
                int sep = 0;
                while (sep < logical.Length && !Space(logical[sep]) && logical[sep] is not ('=' or ':'))
                    sep += logical[sep] == '\\' ? 2 : 1;
                if (sep == 0 || sep > logical.Length) throw Invalid();
                string key = Decode(logical[..sep]);
                if (!seen.Add(key)) throw Invalid();
                int value = sep;
                while (value < logical.Length && Space(logical[value])) value++;
                if (value < logical.Length && logical[value] is '=' or ':') value++;
                while (value < logical.Length && Space(logical[value])) value++;
                string raw = Decode(logical[value..]);
                var (index, physical) = spans.Last(x => x.Logical <= value);
                int from = physical + value-index;
                bool escape = logical[value..].Contains("\\u", StringComparison.Ordinal) || encoding == Encoding.Latin1;
                fields.Add(tree.Leaf(SaveTree.Path("",key), key, "Property", raw,
                    sep < logical.Length && raw.Length <= SaveFormatDetector.MaximumTargetLength
                        ? target => (target, encoding.GetBytes(Encode(target,escape))) : null,
                    offset + encoding.GetByteCount(text.AsSpan(start,from-start)),
                    encoding.GetByteCount(text.AsSpan(from,end-from))));
            }
            offset += encoding.GetByteCount(text.AsSpan(start,next-start));
            start = next;
        }
        return tree.Finish(fields);
    }

    static string Decode(string text)
    {
        var sb = new StringBuilder();
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] != '\\') { sb.Append(text[i]); continue; }
            if (++i >= text.Length) throw Invalid();
            if (text[i] == 'u')
            {
                if (i+4 >= text.Length || !ushort.TryParse(text.AsSpan(i+1,4), NumberStyles.AllowHexSpecifier,
                    CultureInfo.InvariantCulture, out var ch)) throw Invalid();
                sb.Append((char)ch);
                i += 4;
            }
            else sb.Append(text[i] switch { 't'=>'\t','r'=>'\r','n'=>'\n','f'=>'\f',var x=>x });
        }
        string decoded = sb.ToString();
        _ = SaveFormatDetector.Utf8.GetByteCount(decoded);
        return decoded;
    }

    static string Encode(string value, bool escape)
    {
        var sb = new StringBuilder();
        foreach (char c in value)
        {
            if (c == '\\' || c == ' ' && sb.Length == 0) sb.Append('\\');
            if (escape && c > 127 || char.IsControl(c))
                sb.Append("\\u").Append(((int)c).ToString("X4", CultureInfo.InvariantCulture));
            else sb.Append(c);
        }
        return sb.ToString();
    }

    static InvalidDataException Invalid() => new("Java properties 含重复键、非法转义或未完成的续行。");
}
